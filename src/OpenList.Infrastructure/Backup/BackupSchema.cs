using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using OpenList.Infrastructure.Data;

namespace OpenList.Infrastructure.Backup;

public sealed class BackupColumn
{
    public required string Name { get; init; }
    public required Type ClrType { get; init; }
    public required bool IsPrimaryKey { get; init; }
    public RelationalTypeMapping? TypeMapping { get; init; }
}

public sealed class BackupTable
{
    public required string Name { get; init; }
    internal Type? EntityClrType { get; init; }
    public required string? Schema { get; init; }
    public required string Entry { get; init; }
    public required IReadOnlyList<BackupColumn> Columns { get; init; }
    public IReadOnlyList<IReadOnlyList<string>> UniqueIndexes { get; init; } = [];
    public bool Excluded { get; init; }
    public string? ExcludeReason { get; init; }
    public string QualifiedName => string.IsNullOrEmpty(Schema) ? Quote(Name) : $"{Quote(Schema!)}.{Quote(Name)}";
    public IReadOnlyList<BackupColumn> PrimaryKey => Columns.Where(c => c.IsPrimaryKey).ToList();

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}

public static class BackupSchema
{
    public const string SearchIndexTableSuffix = "search_index";

    public static IReadOnlyList<BackupTable> Discover(OpenListDbContext db)
    {
        var tables = new List<BackupTable>();
        foreach (var entity in db.Model.GetEntityTypes().Where(e => !e.IsOwned()))
        {
            var name = entity.GetTableName();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var schema = entity.GetSchema();
            var store = StoreObjectIdentifier.Table(name, schema);
            var keyProperties = entity.FindPrimaryKey()?.Properties ?? [];
            var columns = new List<BackupColumn>();
            foreach (var property in entity.GetProperties().Where(p => !p.IsShadowProperty()))
            {
                var columnName = property.GetColumnName(store);
                if (string.IsNullOrWhiteSpace(columnName)) continue;
                columns.Add(new BackupColumn
                {
                    Name = columnName,
                    ClrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType,
                    IsPrimaryKey = keyProperties.Contains(property),
                    TypeMapping = property.GetRelationalTypeMapping(),
                });
            }
            if (columns.Count == 0 || columns.All(c => !c.IsPrimaryKey))
                throw new BackupException($"Entity {entity.ClrType.Name} has no mapped columns or primary key.");

            var primaryKeyNames = keyProperties.Select(p => p.GetColumnName(store)).ToHashSet(StringComparer.Ordinal);
            var uniqueIndexes = entity.GetIndexes()
                .Where(i => i.IsUnique)
                .Select(i => (IReadOnlyList<string>)i.Properties.Select(p => p.GetColumnName(store)).ToList())
                .Where(columns => columns.Count > 0 && !columns.All(primaryKeyNames.Contains))
                .ToList();
            var excluded = name.EndsWith(SearchIndexTableSuffix, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("media_text_terms", StringComparison.OrdinalIgnoreCase);
            tables.Add(new BackupTable
            {
                Name = name,
                EntityClrType = entity.ClrType,
                Schema = schema,
                Entry = $"{FullBackupFormat.TableEntryPrefix}{name}.json",
                Columns = columns.OrderBy(c => c.Name, StringComparer.Ordinal).ToList(),
                UniqueIndexes = uniqueIndexes,
                Excluded = excluded,
                ExcludeReason = excluded ? "Rebuildable filesystem search index." : null,
            });
        }

        var duplicate = tables.GroupBy(t => t.QualifiedName, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new BackupException($"Multiple EF entities map to table {duplicate.Key}; full restore is ambiguous.");
        return tables.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }

    public static IReadOnlyList<BackupTable> Included(OpenListDbContext db) =>
        Discover(db).Where(t => !t.Excluded).ToList();

    public static string[] GetColumnNames(BackupTable table) => table.Columns.Select(c => c.Name).ToArray();

    public static string[] GetPrimaryKeyNames(BackupTable table) => table.PrimaryKey.Select(c => c.Name).ToArray();

    public static IReadOnlyList<BackupTable> OrderForRestore(IReadOnlyList<BackupTable> tables)
    {
        var priority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["users"] = 0,
            ["settings"] = 1,
            ["storages"] = 2,
            ["metas"] = 3,
            ["sshkeys"] = 4,
            ["authn_credentials"] = 5,
            ["media_libraries"] = 10,
            ["media_content_drafts"] = 17,
            ["media_content_draft_rules"] = 18,
            ["media_content_projections"] = 17,
            ["media_content_projection_rows"] = 18,
            ["media_content_publications"] = 17,
            ["media_content_publication_states"] = 17,
            ["media_content_publication_histories"] = 17,
            ["media_content_published_rows"] = 18,
            ["media_content_artwork_manifests"] = 18,
            ["media_content_sidecar_manifests"] = 18,
            ["media_content_person_artwork_manifests"] = 18,
            ["media_content_sprite_manifests"] = 18,
            ["media_content_transport_manifests"] = 18,
            ["media_content_large_playback_manifests"] = 18,
            ["media_library_root_drafts"] = 19,
            ["media_root_pilots"] = 20,
            ["media_root_pilot_files"] = 21,
            ["media_persons"] = 11,
            ["media_studios"] = 12,
            ["media_series"] = 13,
            ["media_tags"] = 14,
            ["media_wants"] = 15,
            ["media_items"] = 20,
            ["media_library_profiles"] = 19,
            ["media_files"] = 21,
            ["media_field_values"] = 22,
            ["media_extraction_runs"] = 22,
            ["media_field_changes"] = 23,
            ["user_media_file_states"] = 25,
            ["media_scan_logs"] = 22,
            ["media_item_persons"] = 23,
            ["user_media_states"] = 24,
            ["media_watch_sessions"] = 25,
            ["media_playlists"] = 26,
            ["media_playlist_items"] = 27,
            ["media_item_tags"] = 28,
            ["media_follows"] = 30,
            ["media_follow_entries"] = 31,
            ["media_downloads"] = 32,
            ["media_rss_subscriptions"] = 16,
            ["media_rss_candidates"] = 33,
            ["backup_plans"] = 35,
            ["backup_runs"] = 36,
            ["jellyfin_clients"] = 38,
            ["tasks"] = 40,
            ["resource_catalog"] = 41,
            ["resource_native_identities"] = 42,
            ["resource_location_history"] = 42,
            ["resource_discovery_candidates"] = 42,
            ["media_work_ownership"] = 42,
            ["media_library_item_links"] = 43,
            ["media_playback_units"] = 43,
            ["media_file_resource_links"] = 44,
            ["media_library_source_links"] = 45,
            ["media_unit_progress"] = 45,
            ["resource_intake_queue"] = 46,
            ["resource_graph_receipts"] = 46,
            ["primary_metadata_policies"] = 47,
            ["work_metadata_revisions"] = 47,
            ["work_metadata_sync_targets"] = 47,
            ["work_metadata_operations"] = 48,
            ["standalone_provider_text_events"] = 48,
            ["standalone_text_reader_epoch"] = 48,
            ["standalone_text_reader_events"] = 49,
            ["standalone_poster_events"] = 49,
            ["standalone_poster_objects"] = 50,
            ["standalone_poster_reader_epoch"] = 51,
            ["standalone_poster_reader_events"] = 52,
            ["work_metadata_assets"] = 48,
            ["work_metadata_sync_receipts"] = 48,
        };
        return tables
            .OrderBy(t => priority.GetValueOrDefault(ShortName(t.Name), 50))
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static string ShortName(string tableName)
    {
        var underscore = tableName.IndexOf('_');
        return underscore >= 0 && underscore < tableName.Length - 1 ? tableName[(underscore + 1)..] : tableName;
    }

    public static object? DecodeValue(BackupColumn column, System.Text.Json.JsonElement value)
    {
        if (value.ValueKind == System.Text.Json.JsonValueKind.Null) return DBNull.Value;
        var type = column.ClrType;
        if (type == typeof(string)) return value.GetString();
        if (type == typeof(bool))
            return value.ValueKind == JsonValueKind.Number ? value.GetInt64() != 0 : value.GetBoolean();
        if (type == typeof(byte)) return Convert.ToByte(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(short)) return Convert.ToInt16(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(int)) return Convert.ToInt32(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(long)) return Convert.ToInt64(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(uint)) return Convert.ToUInt32(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(ulong)) return Convert.ToUInt64(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(ushort)) return Convert.ToUInt16(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(sbyte)) return Convert.ToSByte(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(float)) return Convert.ToSingle(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(double)) return Convert.ToDouble(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(decimal)) return Convert.ToDecimal(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture);
        if (type == typeof(Guid)) return Guid.Parse(value.GetString() ?? throw Invalid(column));
        if (type == typeof(DateTime)) return ParseDateTime(value, column);
        if (type == typeof(DateTimeOffset)) return ParseDateTimeOffset(value, column);
        if (type.IsEnum) return Convert.ChangeType(Convert.ToInt64(GetScalar(value), System.Globalization.CultureInfo.InvariantCulture), Enum.GetUnderlyingType(type));
        if (type == typeof(byte[])) return Convert.FromBase64String(value.GetString() ?? string.Empty);
        if (type == typeof(JsonElement)) return value.Clone();
        throw new BackupException($"Unsupported CLR type {type.Name} for column {column.Name}.");
    }

    private static object? GetScalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static DateTime ParseDateTime(JsonElement value, BackupColumn column)
    {
        if (value.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
            return parsed;
        throw Invalid(column);
    }

    private static DateTimeOffset ParseDateTimeOffset(JsonElement value, BackupColumn column)
    {
        if (value.ValueKind == JsonValueKind.String &&
            // PostgreSQL 的 timestamptz 边界值可能以无时区的 DateTime.MinValue 返回。
            // 按本机时区解析会在正偏移地区下溢。
            DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;
        throw Invalid(column);
    }

    private static BackupException Invalid(BackupColumn column) =>
        new($"Backup value for column {column.Name} is not a valid {column.ClrType.Name}.");

    public static void AddParameter(DbCommand command, string name, object? value, BackupColumn? column = null)
    {
        DbParameter parameter;
        if (column?.TypeMapping is not null)
        {
            // 由 EF provider 完成 CLR→provider 值转换及 NpgsqlDbType/SqliteType 配置。
            // EF 在值转换后才写入 DBNull，提前传入会让可空枚举转换器尝试解析 DBNull。
            parameter = column.TypeMapping.CreateParameter(command, name, value is DBNull ? null : value, nullable: value is null or DBNull);
        }
        else
        {
            parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
        }
        command.Parameters.Add(parameter);
    }
}

public static class BackupJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
    };
}
