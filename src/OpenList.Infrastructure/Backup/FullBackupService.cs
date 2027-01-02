using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// 版本化完整逻辑备份。使用 EF 模型获取真实表/列名，使用 ADO.NET 流式读取和参数化写入。
/// </summary>
public sealed class FullBackupService
{
    private const int MaxRowsPerTable = 5_000_000;

    private readonly OpenListDbContext _db;
    private readonly DatabaseConfig _database;
    private readonly BackupMaintenanceGate _maintenance;
    private readonly TimeProvider _time;
    private readonly ILogger<FullBackupService>? _logger;
    private readonly TaskService? _tasks;

    internal Func<string, long, Task>? BeforeRowInsertAsync { get; set; }

    public FullBackupService(
        OpenListDbContext db,
        DatabaseConfig database,
        BackupMaintenanceGate maintenance,
        TimeProvider? time = null,
        ILogger<FullBackupService>? logger = null,
        TaskService? tasks = null)
    {
        _db = db;
        _database = database;
        _maintenance = maintenance;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _tasks = tasks;
    }

    public async Task<BackupManifest> ExportAsync(Stream output, string? password, CancellationToken ct = default)
    {
        var tables = BackupSchema.Included(_db);
        var now = _time.GetUtcNow().ToString("O");
        var descriptor = new BackupDescriptor { CreatedAt = now };
        if (!string.IsNullOrEmpty(password))
        {
            var (salt, nonce, verifier) = BackupCrypto.CreateParameters(password);
            descriptor.Encrypted = true;
            descriptor.Kdf = "PBKDF2-SHA256";
            descriptor.Iterations = FullBackupFormat.Pbkdf2Iterations;
            descriptor.Salt = salt;
            descriptor.Nonce = nonce;
            descriptor.ChunkSize = FullBackupFormat.ChunkSize;
            descriptor.PasswordVerifier = verifier;
        }

        var manifest = new BackupManifest
        {
            CreatedAt = now,
            Provider = _db.Database.ProviderName ?? _database.Type,
            AppVersion = typeof(FullBackupService).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            Migrations = (await _db.Database.GetAppliedMigrationsAsync(ct)).ToList(),
            ExcludedTables = BackupSchema.Discover(_db).Where(t => t.Excluded).Select(t => t.Name).ToList(),
            Warnings =
            [
                "Media files, thumbnails, subtitles and other on-disk assets are not included.",
                "Restore replaces all included tables with the records in this backup.",
                "Unfinished task states are historical only; running work is not resumed by restore.",
            ],
        };

        byte[]? key = descriptor.Encrypted
            ? BackupCrypto.DeriveKey(password!, descriptor.Salt!, descriptor.Iterations!.Value)
            : null;
        await using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        WriteJsonEntry(zip, FullBackupFormat.DescriptorEntry, descriptor);
        var connection = _db.Database.GetDbConnection();
        var ownsConnection = connection.State != System.Data.ConnectionState.Open;
        if (ownsConnection) await connection.OpenAsync(ct);
        try
        {
            foreach (var table in tables)
            {
                ct.ThrowIfCancellationRequested();
                var tableManifest = new BackupTableManifest
                {
                    Name = table.Name,
                    Entry = table.Entry,
                    Columns = BackupSchema.GetColumnNames(table).ToList(),
                    PrimaryKey = BackupSchema.GetPrimaryKeyNames(table).ToList(),
                };
                if (key is not null)
                {
                    tableManifest.Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(FullBackupFormat.NonceSize));
                }

                var entry = zip.CreateEntry(table.Entry, CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                await using var temporary = new FileStream(
                    Path.Combine(Path.GetTempPath(), $"openlist-backup-{Guid.NewGuid():N}.json"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                using var sha = SHA256.Create();
                var hashing = new CryptoStream(temporary, sha, CryptoStreamMode.Write, leaveOpen: true);
                var writer = new Utf8JsonWriter(hashing);
                try
                {
                    writer.WriteStartArray();
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"SELECT {string.Join(", ", table.Columns.Select((c, i) => $"{BackupTable.Quote(c.Name)} AS c{i}"))} FROM {table.QualifiedName}" +
                        StandaloneProviderTextReaderRestoreGuard.ExportOrder(table);
                    command.CommandTimeout = 300;
                    await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
                    while (await reader.ReadAsync(ct))
                    {
                        writer.WriteStartObject();
                        for (var i = 0; i < table.Columns.Count; i++)
                        {
                            var column = table.Columns[i];
                            writer.WritePropertyName(column.Name);
                            if (await reader.IsDBNullAsync(i, ct))
                            {
                                writer.WriteNullValue();
                                continue;
                            }
                            var value = reader.GetValue(i);
                            JsonSerializer.Serialize(writer, value, value.GetType(), BackupJson.Options);
                        }
                        writer.WriteEndObject();
                        tableManifest.Rows++;
                        if (tableManifest.Rows > MaxRowsPerTable)
                            throw new BackupException($"Table {table.Name} exceeds the backup row limit.");
                    }
                    writer.WriteEndArray();
                    await writer.FlushAsync(ct);
                    await hashing.FlushFinalBlockAsync(ct);
                }
                finally
                {
                    await writer.DisposeAsync();
                    await hashing.DisposeAsync();
                }

                tableManifest.Sha256 = Convert.ToHexString(sha.Hash ?? []).ToLowerInvariant();
                temporary.Position = 0;
                if (key is not null)
                    await BackupCrypto.EncryptAsync(temporary, entryStream, key, tableManifest.Nonce!, table.Name, ct);
                else
                    await temporary.CopyToAsync(entryStream, 64 * 1024, ct);
                manifest.Tables.Add(tableManifest);
            }
        }
        finally
        {
            if (ownsConnection) await connection.CloseAsync();
        }

        var manifestJson = JsonSerializer.Serialize(manifest, BackupJson.Options);
        WriteTextEntry(zip, FullBackupFormat.ManifestEntry, manifestJson);
        if (key is not null)
        {
            var mac = BackupCrypto.ComputeManifestMac(key, manifestJson);
            WriteBinaryEntry(zip, FullBackupFormat.ManifestMacEntry, mac);
        }
        return manifest;
    }

    public async Task<BackupPreview> PreviewAsync(Stream archiveStream, string? password, CancellationToken ct = default)
    {
        using var archive = OpenArchive(archiveStream);
        var descriptor = ReadDescriptor(archive);
        ValidateVersion(descriptor);
        var manifestJson = await ReadManifestTextAsync(archive, ct);
        var manifest = DeserializeManifest(manifestJson);
        var currentProviderName = _db.Database.ProviderName ?? _database.Type;
        var preview = new BackupPreview
        {
            Format = manifest.Format,
            Version = manifest.Version,
            AppVersion = manifest.AppVersion,
            CreatedAt = manifest.CreatedAt,
            Provider = manifest.Provider,
            CurrentProvider = currentProviderName,
            Encrypted = descriptor.Encrypted,
            Warnings = [.. manifest.Warnings],
            BackupMigrations = [.. manifest.Migrations],
            ExcludedTables = BackupSchema.Discover(_db).Where(t => t.Excluded).Select(t => t.Name).ToList(),
        };
        void AddBlocker(string code, string message)
        {
            preview.Errors.Add(message);
            preview.Checks.Add(new BackupCheck { Code = code, Severity = "blocker", Message = message });
        }
        void AddWarning(string code, string message)
        {
            preview.Checks.Add(new BackupCheck { Code = code, Severity = "warning", Message = message });
        }
        foreach (var warning in manifest.Warnings)
            AddWarning("backup_warning", warning);
        if (preview.ExcludedTables.Count > 0)
            preview.Checks.Add(new BackupCheck
            {
                Code = "excluded_tables",
                Severity = "info",
                Message = "Rebuildable tables excluded from this backup: " + string.Join(", ", preview.ExcludedTables),
            });
        AddWarning("login_invalidated", "Restoring invalidates existing sign-in tokens; administrators must sign in again.");

        var current = BackupSchema.Included(_db).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var appliedMigrations = (await _db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        preview.CurrentMigrations = [.. appliedMigrations];
        var appliedMigrationsSet = appliedMigrations.ToHashSet(StringComparer.Ordinal);
        var backupMigrationsSet = manifest.Migrations.ToHashSet(StringComparer.Ordinal);
        foreach (var migration in manifest.Migrations)
        {
            if (!appliedMigrationsSet.Contains(migration))
            {
                preview.MigrationsInBackupOnly.Add(migration);
                AddBlocker("migration_unknown", $"Backup contains a migration unknown to this application version: {migration}");
            }
        }
        foreach (var migration in appliedMigrations)
        {
            if (!backupMigrationsSet.Contains(migration))
            {
                preview.MigrationsInCurrentOnly.Add(migration);
                AddWarning("migration_newer_in_current", $"Current database has a migration not present in this backup: {migration}");
            }
        }
        var archiveErrors = new List<string>();
        ValidateArchiveEntries(archive, archiveErrors);
        foreach (var error in archiveErrors) AddBlocker("unsafe_archive_entry", error);

        var provider = NormalizeProvider(manifest.Provider);
        var currentProvider = NormalizeProvider(currentProviderName);
        preview.ProviderMatches = provider == currentProvider;
        if (!preview.ProviderMatches)
            AddBlocker("provider_mismatch", $"Cross-database restore is not supported: backup={manifest.Provider}, current={currentProviderName}.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in manifest.Tables)
        {
            if (!seen.Add(table.Name)) { AddBlocker("duplicate_table", $"Duplicate manifest table: {table.Name}"); continue; }
            if (!current.TryGetValue(table.Name, out var schema))
            {
                AddBlocker("unknown_table", $"Unknown or excluded table: {table.Name}");
                continue;
            }
            if (!table.Columns.SequenceEqual(BackupSchema.GetColumnNames(schema), StringComparer.Ordinal))
                AddBlocker("column_mismatch", $"Column mismatch: {table.Name}");
            if (!table.PrimaryKey.SequenceEqual(BackupSchema.GetPrimaryKeyNames(schema), StringComparer.Ordinal))
                AddBlocker("primary_key_mismatch", $"Primary key mismatch: {table.Name}");
            if (table.Entry != schema.Entry) AddBlocker("invalid_entry", $"Invalid entry path: {table.Name}");
            if (table.Rows is < 0 or > MaxRowsPerTable) AddBlocker("invalid_rows", $"Invalid row count: {table.Name}");
            preview.Tables.Add(new BackupTablePreview { Name = table.Name, Rows = table.Rows });
            preview.TotalRows += Math.Max(0, table.Rows);
        }
        foreach (var missing in current.Keys.Where(name => !seen.Contains(name)))
            AddBlocker("missing_table", $"Missing table: {missing}");

        byte[]? key = null;
        if (descriptor.Encrypted)
        {
            if (string.IsNullOrEmpty(password))
            {
                AddBlocker("password_required", "Backup password is required.");
                return preview;
            }
            try
            {
                key = BackupCrypto.DeriveKey(password, descriptor.Salt!, descriptor.Iterations!.Value);
                BackupCrypto.VerifyPassword(key, descriptor.Nonce!, descriptor.PasswordVerifier!);
                VerifyManifestMac(archive, manifestJson, key);
            }
            catch (BackupException ex)
            {
                var code = ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                    ? "password_invalid"
                    : "manifest_invalid";
                AddBlocker(code, ex.Message);
                return preview;
            }
        }
        else if (archive.GetEntry(FullBackupFormat.ManifestMacEntry) is not null)
        {
            AddBlocker("unexpected_mac", "Unencrypted backup must not contain a manifest MAC.");
            return preview;
        }

        if (preview.Errors.Count > 0) return preview;
        var hasUser = false;
        var usersSchema = current.Values.FirstOrDefault(t => BackupSchema.ShortName(t.Name).Equals("users", StringComparison.OrdinalIgnoreCase));
        if (usersSchema is null)
        {
            AddBlocker("users_table_missing", "The users table is missing from the current model.");
            return preview;
        }
        var usernameColumn = usersSchema.Columns.FirstOrDefault(c => c.Name.Equals("Username", StringComparison.OrdinalIgnoreCase));
        var disabledColumn = usersSchema.Columns.FirstOrDefault(c => c.Name.Equals("Disabled", StringComparison.OrdinalIgnoreCase));
        if (usernameColumn is null) AddBlocker("username_missing", "The users table has no Username column.");
        if (usersSchema.PrimaryKey.Count != 1) AddBlocker("users_primary_key", "The users table must have exactly one primary key.");
        var budget = new DecompressedBudget();
        // Decode works first; retain only standalone IDs, not every historical
        // file or ordinary work. An orphan ordinary ItemId remains legal.
        var standaloneItems = new HashSet<long>();
        foreach (var table in manifest.Tables.OrderBy(t => BackupSchema.ShortName(t.Name).Equals("media_items", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            try
            {
                var count = 0L;
                var schema = current[table.Name];
                var readerOrder = new StandaloneProviderTextReaderRestoreGuard.RowOrder();
                await foreach (var row in ReadRowsAsync(archive, descriptor, table, schema, key, budget, ct))
                {
                    readerOrder.Check(schema, row);
                    count++;
                    var shortName=BackupSchema.ShortName(table.Name);
                    if(shortName.Equals("media_items",StringComparison.OrdinalIgnoreCase)&&row.GetValueOrDefault("WorkOrigin") is (int)MediaWorkOrigin.Standalone)
                        standaloneItems.Add(Convert.ToInt64(GetRowValue(row,"Id"),System.Globalization.CultureInfo.InvariantCulture));
                    if(shortName.Equals("media_files",StringComparison.OrdinalIgnoreCase)&&standaloneItems.Contains(Convert.ToInt64(GetRowValue(row,"ItemId"),System.Globalization.CultureInfo.InvariantCulture)))
                        throw new BackupException("Standalone work cannot have associated files.");
                    if (BackupSchema.ShortName(table.Name).Equals("users", StringComparison.OrdinalIgnoreCase))
                    {
                        var id = Convert.ToInt64(GetRowValue(row, table.PrimaryKey[0]), System.Globalization.CultureInfo.InvariantCulture);
                        var username = row.GetValueOrDefault(usernameColumn!.Name) as string;
                        var disabled = disabledColumn is not null && row.GetValueOrDefault(disabledColumn.Name) is true;
                        if (id > 0 && !string.IsNullOrWhiteSpace(username) && !disabled)
                            hasUser = true;
                        else if (id == 0)
                            AddBlocker("anonymous_user_present", "The users table contains the anonymous guest id 0.");
                    }
                }
                if (count != table.Rows)
                    AddBlocker("row_count_mismatch", $"Row count mismatch for {table.Name}: expected {table.Rows}, actual {count}.");
            }
            catch (Exception ex) when (ex is BackupException or JsonException or NotSupportedException or FormatException)
            {
                AddBlocker("integrity_error", $"{table.Name}: {ex.Message}");
            }
        }
        if (!hasUser) AddBlocker("no_admin", "Backup does not contain an administrator user row.");
        preview.CanRestoreAfterValidation();
        return preview;
    }

    // A2.2b2: only the successful isolated restore transaction can append
    // terminal quarantine evidence. Never alter the existing intent, invent a
    // receipt/result, invoke a provider, or resume an unknown operation.
    private async Task<bool> SupersedeStandaloneProviderPendingAsync(IReadOnlyList<BackupTable> schemas,
        System.Data.Common.DbTransaction transaction, DateTimeOffset restoreTime,
        StandaloneProviderRestoreGuard captured, CancellationToken ct)
    {
        const int maxRows = 10_000;
        if (!_maintenance.IsRestoring || _db.Database.CurrentTransaction is not { } active ||
            !ReferenceEquals(active.GetDbTransaction(), transaction))
            throw new BackupException("Standalone provider restore requires the active restore transaction.", 409);

        var ledger = await _db.Set<StandaloneProviderTextEvent>().AsNoTracking().Take(maxRows + 1).ToListAsync(ct);
        if (ledger.Count > maxRows) throw new BackupException("Standalone provider restore evidence exceeds limits.", 409);
        var pending = new List<StandaloneProviderTextEvent>();
        foreach (var group in ledger.GroupBy(e => e.OperationId))
        {
            var pair = group.OrderBy(e => e.Phase).ToArray();
            if (pair.Length is < 1 or > 2 || !StandaloneProviderTextEventRules.Valid(pair[0]) || pair[0].Phase != 1 ||
                (pair.Length == 2 && !StandaloneProviderTextEventRules.MatchingTerminal(pair[0], pair[1])))
                throw new BackupException("Standalone provider restore has an invalid intent or terminal.", 409);
            if (pair.Length == 1 && !captured.PreserveKnownMixedPending(pair[0])) pending.Add(pair[0]);
        }
        if (pending.Count == 0) return false;
        if (ledger.Count + pending.Count > maxRows)
            throw new BackupException("Standalone provider restore terminal inventory exceeds limits.", 409);

        // Map strictly by the registered EF entity and backup schema. Both
        // providers use the exact same type mappings as the archive row inserts.
        // Tracked SaveChanges is intentionally not available during restore.
        var entity = _db.Model.FindEntityType(typeof(StandaloneProviderTextEvent));
        var tableName = entity?.GetTableName();
        if (entity == null || tableName == null) throw new BackupException("Standalone provider restore table mapping is missing.", 409);
        var schema = entity.GetSchema();
        var store = StoreObjectIdentifier.Table(tableName, schema);
        var table = schemas.SingleOrDefault(t => t.Name == tableName && t.Schema == schema)
            ?? throw new BackupException("Standalone provider restore table is not included in backup.", 409);
        var sql = $"INSERT INTO {table.QualifiedName} ({string.Join(", ", table.Columns.Select(c => BackupTable.Quote(c.Name)))}) VALUES ({string.Join(", ", table.Columns.Select((_, i) => $"@p{i}"))})";
        var connection = _db.Database.GetDbConnection();
        var normalizedTime = new DateTimeOffset(restoreTime.UtcTicks - restoreTime.UtcTicks % 10, TimeSpan.Zero);
        foreach (var intent in pending)
        {
            var terminal = new StandaloneProviderTextEvent
            {
                OperationId = intent.OperationId, RequestId = intent.RequestId, Phase = 2, Version = intent.Version,
                ActorId = intent.ActorId, LibraryId = intent.LibraryId, ItemId = intent.ItemId,
                ExpectedItemRevision = intent.ExpectedItemRevision, ExpectedHistoryRevision = intent.ExpectedHistoryRevision,
                SourceAlias = intent.SourceAlias, ScopeDigest = intent.ScopeDigest, CandidateDigest = intent.CandidateDigest,
                SelectionDigest = intent.SelectionDigest, Status = "superseded",
                RecordedAt = normalizedTime < intent.RecordedAt ? intent.RecordedAt : normalizedTime
            };
            if (!StandaloneProviderTextEventRules.MatchingTerminal(intent, terminal))
                throw new BackupException("Standalone provider restore terminal is invalid.", 409);
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(terminal.OperationId)] = terminal.OperationId, [nameof(terminal.RequestId)] = terminal.RequestId,
                [nameof(terminal.Phase)] = terminal.Phase, [nameof(terminal.Version)] = terminal.Version,
                [nameof(terminal.ActorId)] = terminal.ActorId, [nameof(terminal.LibraryId)] = terminal.LibraryId, [nameof(terminal.ItemId)] = terminal.ItemId,
                [nameof(terminal.ExpectedItemRevision)] = terminal.ExpectedItemRevision, [nameof(terminal.ExpectedHistoryRevision)] = terminal.ExpectedHistoryRevision,
                [nameof(terminal.SourceAlias)] = terminal.SourceAlias, [nameof(terminal.ScopeDigest)] = terminal.ScopeDigest,
                [nameof(terminal.CandidateDigest)] = terminal.CandidateDigest, [nameof(terminal.SelectionDigest)] = terminal.SelectionDigest,
                [nameof(terminal.Status)] = terminal.Status, [nameof(terminal.ResultItemRevision)] = null,
                [nameof(terminal.ResultHistoryRevision)] = null, [nameof(terminal.SnapshotDigest)] = null,
                [nameof(terminal.RecordedAt)] = terminal.RecordedAt
            };
            var columns = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in properties)
            {
                var column = entity.FindProperty(property.Key)?.GetColumnName(store);
                if (column == null || !columns.TryAdd(column, property.Value))
                    throw new BackupException("Standalone provider restore column mapping is invalid.", 409);
            }
            if (columns.Count != table.Columns.Count || table.Columns.Any(c => !columns.ContainsKey(c.Name) || c.TypeMapping == null))
                throw new BackupException("Standalone provider restore column inventory does not match the model.", 409);

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = sql;
            for (var i = 0; i < table.Columns.Count; i++)
                BackupSchema.AddParameter(insert, $"@p{i}", columns[table.Columns[i].Name], table.Columns[i]);
            if (await insert.ExecuteNonQueryAsync(ct) != 1)
                throw new BackupException("Standalone provider restore terminal was not appended exactly once.", 409);
            var persisted = await _db.Set<StandaloneProviderTextEvent>().AsNoTracking()
                .Where(e => e.OperationId == intent.OperationId).OrderBy(e => e.Phase).ToListAsync(ct);
            if (persisted.Count != 2 || !StandaloneProviderTextEventRules.MatchingTerminal(persisted[0], persisted[1]) ||
                JsonSerializer.Serialize(persisted[0]) != JsonSerializer.Serialize(intent) ||
                JsonSerializer.Serialize(persisted[1]) != JsonSerializer.Serialize(terminal) ||
                !persisted[1].RecordedAt.EqualsExact(terminal.RecordedAt))
                throw new BackupException("Standalone provider restore terminal readback is inconsistent.", 409);
        }
        return true;
    }
    // B1.2d2: only this accepted full restore, after all existing guards,
    // may append pending poster quarantine. No provider, result, receipt,
    // object, read grant, or retry is created.
    private async Task<Dictionary<Guid, StandalonePosterEvent>> SupersedeStandalonePosterPendingAsync(
        IReadOnlyList<BackupTable> schemas, System.Data.Common.DbTransaction transaction,
        DateTimeOffset restoreTime, CancellationToken ct)
    {
        if (!_maintenance.IsRestoring || _db.Database.CurrentTransaction is not { } active ||
            !ReferenceEquals(active.GetDbTransaction(), transaction))
            throw new BackupException("Standalone poster restore requires the active restore transaction.", 409);
        const int maxRows = StandalonePosterArchiveBudget.MaxEvents;
        var ledger = await _db.Set<StandalonePosterEvent>().AsNoTracking().Take(maxRows + 1).ToListAsync(ct);
        if (ledger.Count > maxRows) throw new BackupException("Standalone poster evidence exceeds limits.", 409);
        var pending = new List<StandalonePosterEvent>();
        foreach (var group in ledger.GroupBy(e => e.OperationId))
        {
            var pair = group.OrderBy(e => e.Phase).ToArray();
            if (pair.Length is < 1 or > 2 || pair[0].Phase != 1 || !StandalonePosterEvidenceRules.Valid(pair[0]) ||
                pair.Length == 2 && !StandalonePosterEvidenceRules.MatchingTerminal(pair[0], pair[1]))
                throw new BackupException("Standalone poster restore intent or terminal is invalid.", 409);
            if (pair.Length == 1) pending.Add(pair[0]);
        }
        var appended = new Dictionary<Guid, StandalonePosterEvent>();
        if (pending.Count == 0) return appended;
        if (ledger.Count + pending.Count > maxRows) throw new BackupException("Standalone poster terminal inventory exceeds limits.", 409);
        var entity = _db.Model.FindEntityType(typeof(StandalonePosterEvent));
        var tableName = entity?.GetTableName();
        if (entity == null || tableName == null) throw new BackupException("Standalone poster restore table mapping is missing.", 409);
        var schema = entity.GetSchema();
        var store = StoreObjectIdentifier.Table(tableName, schema);
        var table = schemas.SingleOrDefault(t => t.Name == tableName && t.Schema == schema && t.EntityClrType == typeof(StandalonePosterEvent))
            ?? throw new BackupException("Standalone poster restore table is not included.", 409);
        var sql = $"INSERT INTO {table.QualifiedName} ({string.Join(", ", table.Columns.Select(c => BackupTable.Quote(c.Name)))}) VALUES ({string.Join(", ", table.Columns.Select((_, i) => $"@p{i}"))})";
        var connection = _db.Database.GetDbConnection();
        var normalizedTime = new DateTimeOffset(restoreTime.UtcTicks - restoreTime.UtcTicks % 10, TimeSpan.Zero);
        foreach (var intent in pending)
        {
            var terminal = new StandalonePosterEvent
            {
                OperationId = intent.OperationId, RequestId = intent.RequestId, Version = intent.Version,
                ActorId = intent.ActorId, LibraryId = intent.LibraryId, ItemId = intent.ItemId,
                TextRevision = intent.TextRevision, TextHistoryRevision = intent.TextHistoryRevision,
                OwnershipRevision = intent.OwnershipRevision, MembershipRevision = intent.MembershipRevision,
                PolicyRevision = intent.PolicyRevision, Kind = intent.Kind, SourceAlias = intent.SourceAlias, ExternalId = intent.ExternalId,
                TextOperationId = intent.TextOperationId, TextRequestId = intent.TextRequestId,
                ChainDigest = intent.ChainDigest, SnapshotDigest = intent.SnapshotDigest, ScopeDigest = intent.ScopeDigest,
                HostDigest = intent.HostDigest, DescriptorDigest = intent.DescriptorDigest, ApprovalDigest = intent.ApprovalDigest,
                Phase = 2, TextPhase = intent.TextPhase, Status = "superseded",
                RecordedAt = normalizedTime < intent.RecordedAt ? intent.RecordedAt : normalizedTime
            };
            if (!StandalonePosterEvidenceRules.MatchingTerminal(intent, terminal))
                throw new BackupException("Standalone poster restore terminal is invalid.", 409);
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(terminal.OperationId)] = terminal.OperationId, [nameof(terminal.RequestId)] = terminal.RequestId,
                [nameof(terminal.Version)] = terminal.Version, [nameof(terminal.ActorId)] = terminal.ActorId,
                [nameof(terminal.LibraryId)] = terminal.LibraryId, [nameof(terminal.ItemId)] = terminal.ItemId,
                [nameof(terminal.TextRevision)] = terminal.TextRevision, [nameof(terminal.TextHistoryRevision)] = terminal.TextHistoryRevision,
                [nameof(terminal.OwnershipRevision)] = terminal.OwnershipRevision, [nameof(terminal.MembershipRevision)] = terminal.MembershipRevision,
                [nameof(terminal.PolicyRevision)] = terminal.PolicyRevision, [nameof(terminal.Kind)] = terminal.Kind,
                [nameof(terminal.SourceAlias)] = terminal.SourceAlias, [nameof(terminal.ExternalId)] = terminal.ExternalId,
                [nameof(terminal.TextOperationId)] = terminal.TextOperationId, [nameof(terminal.TextRequestId)] = terminal.TextRequestId,
                [nameof(terminal.ChainDigest)] = terminal.ChainDigest, [nameof(terminal.SnapshotDigest)] = terminal.SnapshotDigest,
                [nameof(terminal.ScopeDigest)] = terminal.ScopeDigest, [nameof(terminal.HostDigest)] = terminal.HostDigest,
                [nameof(terminal.DescriptorDigest)] = terminal.DescriptorDigest, [nameof(terminal.ApprovalDigest)] = terminal.ApprovalDigest,
                [nameof(terminal.Phase)] = terminal.Phase, [nameof(terminal.TextPhase)] = terminal.TextPhase,
                [nameof(terminal.Status)] = terminal.Status, [nameof(terminal.AssetRevision)] = null,
                [nameof(terminal.SourceSha256)] = null, [nameof(terminal.CanonicalSha256)] = null,
                [nameof(terminal.ByteLength)] = null, [nameof(terminal.Width)] = null, [nameof(terminal.Height)] = null,
                [nameof(terminal.Channels)] = null, [nameof(terminal.RecordedAt)] = terminal.RecordedAt
            };
            var columns = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in properties)
            {
                var column = entity.FindProperty(property.Key)?.GetColumnName(store);
                if (column == null || !columns.TryAdd(column, property.Value))
                    throw new BackupException("Standalone poster restore column mapping is invalid.", 409);
            }
            if (columns.Count != table.Columns.Count || table.Columns.Any(c => !columns.ContainsKey(c.Name) || c.TypeMapping == null))
                throw new BackupException("Standalone poster restore column inventory does not match the model.", 409);
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = sql;
            for (var i = 0; i < table.Columns.Count; i++)
                BackupSchema.AddParameter(insert, $"@p{i}", columns[table.Columns[i].Name], table.Columns[i]);
            if (await insert.ExecuteNonQueryAsync(ct) != 1)
                throw new BackupException("Standalone poster restore terminal was not appended exactly once.", 409);
            var persisted = await _db.Set<StandalonePosterEvent>().AsNoTracking()
                .Where(e => e.OperationId == intent.OperationId).OrderBy(e => e.Phase).ToListAsync(ct);
            if (persisted.Count != 2 || !StandalonePosterEvidenceRules.MatchingTerminal(persisted[0], persisted[1]) ||
                JsonSerializer.Serialize(persisted[0]) != JsonSerializer.Serialize(intent) ||
                JsonSerializer.Serialize(persisted[1]) != JsonSerializer.Serialize(terminal) ||
                !persisted[1].RecordedAt.EqualsExact(terminal.RecordedAt))
                throw new BackupException("Standalone poster restore terminal readback is inconsistent.", 409);
            appended.Add(terminal.OperationId, terminal);
        }
        return appended;
    }
    public async Task<BackupRestoreResult> RestoreAsync(
        Stream archiveStream,
        string? password,
        string? safetyBackupDirectory,
        CancellationToken ct = default)
    {
        _maintenance.EnsureWritesAllowed("restore");
        using var restoreScope = _maintenance.BeginRestore();
        if (await HasUnfinishedTasksAsync(ct))
            throw new BackupException("Wait for running tasks to finish or cancel them before restoring.", 409);

        var preview = await PreviewAsync(archiveStream, password, ct);
        if (!preview.CanRestore)
            throw new BackupException("Backup validation failed: " + string.Join(" ", preview.Errors));
        if (!archiveStream.CanSeek) throw new BackupException("Restore requires a seekable stream.");
        archiveStream.Position = 0;

        // The newly introduced poster tables have an independent relational
        // hard limit. Check under the accepted restore gate before optional
        // safety backup can read current BLOBs; repeat inside the transaction.
        await StandalonePosterArchiveBudget.VerifyDatabaseBudgetAsync(_db, ct);
        string? safetyFile = null;
        if (!string.IsNullOrWhiteSpace(safetyBackupDirectory))
        {
            var finalSafety = Path.Combine(safetyBackupDirectory, $"pre-restore-{_time.GetUtcNow():yyyyMMdd-HHmmss-fff}.zip");
            var tempSafety = finalSafety + ".tmp";
            try
            {
                Directory.CreateDirectory(safetyBackupDirectory);
                await using (var file = new FileStream(tempSafety, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await ExportAsync(file, null, ct);
                    await file.FlushAsync(ct);
                }
                await using (var check = new FileStream(tempSafety, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var safetyPreview = await PreviewAsync(check, null, ct);
                    if (!safetyPreview.CanRestore)
                        throw new BackupException(
                            "Emergency safety backup failed validation; restore aborted. " + string.Join(" ", safetyPreview.Errors), 500);
                }
                File.Move(tempSafety, finalSafety, overwrite: false);
                safetyFile = finalSafety;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                try { if (File.Exists(tempSafety)) File.Delete(tempSafety); } catch { /* best effort */ }
                if (ex is BackupException backup && backup.Message.StartsWith("Emergency safety backup failed", StringComparison.Ordinal))
                    throw;
                throw new BackupException("Emergency safety backup failed; restore aborted. " + ex.Message, 500, ex);
            }
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var connection = _db.Database.GetDbConnection();
        var committed = false;
        var readerEvidenceCommitAttempted = false;
        var warnings = new List<string>();
        var tasksToReview = new List<BackupTaskReview>();
        var total = 0L;
        var results = new List<BackupTablePreview>();
        try
        {
            using var archive = OpenArchive(archiveStream);
            var descriptor = ReadDescriptor(archive);
            ValidateVersion(descriptor);
            var manifest = DeserializeManifest(await ReadManifestTextAsync(archive, ct));
            warnings.AddRange(manifest.Warnings);
            var key = descriptor.Encrypted
                ? BackupCrypto.DeriveKey(password!, descriptor.Salt!, descriptor.Iterations!.Value)
                : null;
            if (key is not null)
                VerifyManifestMac(archive, await ReadManifestTextAsync(archive, ct), key);
            var schemas = BackupSchema.Included(_db);
            var ordered = BackupSchema.OrderForRestore(schemas);
            var publicationGuard = await PublicationRestoreGuard.CaptureAsync(_db, ct);
            var renameExecutionGuard = await RenameExecutionRestoreGuard.CaptureAsync(_db, ct);
            var resourceGraphGuard = await ResourceGraphRestoreGuard.CaptureAsync(_db, ct);
            var primaryMetadataGuard = await PrimaryMetadataRestoreGuard.CaptureAsync(_db, ct);
            var standaloneProviderGuard = await StandaloneProviderRestoreGuard.CaptureAsync(_db, ct);
            // P4d1d preserves the exact existing ledger and epoch, never foreign
            // grants or historical archives, then only appends restore revocations.
            var readerRestoreGuard = await StandaloneProviderTextReaderRestoreGuard.CaptureAsync(_db, transaction.GetDbTransaction(), _maintenance, ct);
            await StandalonePosterReaderSchemaRestoreGuard.RequireEmptyAsync(_db, false, ct);
            await StandalonePosterArchiveBudget.VerifyDatabaseBudgetAsync(_db, ct);
            var standalonePosterGuard = await StandalonePosterRestoreGuard.CaptureAsync(_db, ct);
            var graphAclGuard = await MediaGraphConsumerRestoreGuard.CaptureAsync(_db,ct);
            var publicationRestoreTime = _time.GetUtcNow();

            foreach (var table in ordered.Reverse())
            {
                if (StandaloneProviderTextReaderRestoreGuard.IsEventTable(table))
                {
                    await readerRestoreGuard.DeleteEventRowsAsync(_db, table, transaction.GetDbTransaction(), ct);
                    continue;
                }
                await using var delete = connection.CreateCommand();
                delete.Transaction = transaction.GetDbTransaction();
                delete.CommandText = $"DELETE FROM {table.QualifiedName}";
                delete.CommandTimeout = 300;
                await delete.ExecuteNonQueryAsync(ct);
            }

            var budget = new DecompressedBudget();
            foreach (var table in ordered)
            {
                var tableManifest = manifest.Tables.Single(t => t.Name == table.Name);
                var inserted = 0L;
                var readerOrder = new StandaloneProviderTextReaderRestoreGuard.RowOrder();
                await foreach (var row in ReadRowsAsync(archive, descriptor, tableManifest, table, key, budget, ct))
                {
                    readerOrder.Check(table, row);
                    if (BeforeRowInsertAsync is not null) await BeforeRowInsertAsync(table.Name, inserted);
                    await using var insert = connection.CreateCommand();
                    insert.Transaction = transaction.GetDbTransaction();
                    var columns = table.Columns;
                    insert.CommandText = $"INSERT INTO {table.QualifiedName} ({string.Join(", ", columns.Select(c => BackupTable.Quote(c.Name)))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"@p{i}"))})";
                    if (BackupSchema.ShortName(table.Name).Equals("tasks", StringComparison.OrdinalIgnoreCase))
                        NormalizeInterruptedTaskRow(row, columns, tasksToReview);
                    // Preserve the derived catalog but never resurrect a read grant from a backup,
                    // even when a restore occurs within the same mount runtime epoch.
                    if (BackupSchema.ShortName(table.Name).Equals("media_root_pilots", StringComparison.OrdinalIgnoreCase))
                    {
                        row["Enabled"] = false;
                        row["Generation"] = Guid.NewGuid().ToString("N");
                        if (inserted == 0) warnings.Add("Additional-root read-only indexes require a new explicit reindex after restore.");
                    }
                    publicationGuard.NormalizeRow(BackupSchema.ShortName(table.Name), row, publicationRestoreTime);
                    for (var i = 0; i < columns.Count; i++)
                        BackupSchema.AddParameter(insert, $"@p{i}", row.GetValueOrDefault(columns[i].Name), columns[i]);
                    await insert.ExecuteNonQueryAsync(ct);
                    inserted++;
                }
                if (inserted != tableManifest.Rows)
                    throw new BackupException($"Row count changed during restore of {table.Name}.");
                total += inserted;
                results.Add(new BackupTablePreview { Name = table.Name, Rows = inserted });
            }

            await readerRestoreGuard.VerifyImportedAsync(_db, transaction.GetDbTransaction(), ct);
            await StandalonePosterReaderSchemaRestoreGuard.RequireEmptyAsync(_db, true, ct);
            if (publicationGuard.VerifyCompleted())
                warnings.Add("Restored publication evidence is inactive; a fresh explicit activation is required. Revoked publications and immutable history remain protected.");
            if (await renameExecutionGuard.VerifyCompletedAsync(_db, ct))
                warnings.Add("Restored rename execution quarantine remains disabled; manual review is required. No execution is resumed.");
            await StandalonePosterArchiveBudget.VerifyDatabaseBudgetAsync(_db, ct);
            await resourceGraphGuard.VerifyAsync(_db, ct);
            await standaloneProviderGuard.VerifyAsync(_db, ct);
            var importedPosterGuard = await standalonePosterGuard.VerifyAsync(_db, ct);
            if (await primaryMetadataGuard.VerifyAndDeactivateAsync(_db, publicationRestoreTime, ct))
                warnings.Add("Restored metadata synchronization targets and unstarted operations require explicit review; unknown attempts remain quarantined.");
            if(await graphAclGuard.VerifyAndDisableAsync(_db,publicationRestoreTime,ct))
                warnings.Add("Restored media graph reader grants are disabled; fresh explicit grants are required.");
            if (await SupersedeStandaloneProviderPendingAsync(schemas, transaction.GetDbTransaction(), publicationRestoreTime, standaloneProviderGuard, ct))
            {
                // Confirm the original current-work evidence is still exact
                // after append; this is not a new writer or authorization.
                await standaloneProviderGuard.VerifyAsync(_db, ct);
                warnings.Add("Restored standalone provider text attempts are superseded; no unconfirmed search or application is resumed.");
            }
            if (standaloneProviderGuard.HasKnownMixedPending)
                await standaloneProviderGuard.VerifyAsync(_db, ct); // known mixed pending must remain exact, never superseded
            var appendedPosters = await SupersedeStandalonePosterPendingAsync(schemas, transaction.GetDbTransaction(), publicationRestoreTime, ct);
            if (appendedPosters.Count != 0)
            {
                await standaloneProviderGuard.VerifyAsync(_db, ct);
                await importedPosterGuard.VerifyAfterSupersedeAsync(_db, appendedPosters, ct);
                warnings.Add("Restored standalone poster attempts are superseded; no unconfirmed artwork is resumed.");
            }
            else await importedPosterGuard.VerifyAfterSupersedeAsync(_db, appendedPosters, ct);
            await StandalonePosterArchiveBudget.VerifyDatabaseBudgetAsync(_db, ct);
            await ResetSequencesAsync(connection, transaction.GetDbTransaction(), ct);
            if (await readerRestoreGuard.RotateAndRevokeAsync(_db, schemas, transaction.GetDbTransaction(), publicationRestoreTime, ct))
                warnings.Add("Standalone text reader grants are disabled after restore; a fresh explicit grant is required.");
            if (readerRestoreGuard.HasEvidence) ct.ThrowIfCancellationRequested();
            readerEvidenceCommitAttempted = readerRestoreGuard.HasEvidence;
            await transaction.CommitAsync(ct);
            committed = true;
            _db.ChangeTracker.Clear();
        }
        catch (Exception ex)
        {
            if (committed)
            {
                // 提交后清理异常：数据已恢复，绝不能回滚已提交事务或闭锁写入。
                _logger?.LogError(ex, "Full restore committed but post-commit cleanup failed; safety={Safety}", safetyFile);
                throw new BackupException(
                    $"Database restore completed, but post-commit cleanup failed. Verify the data (safety backup: {safetyFile ?? "not created"}). Original error: {ex.Message}",
                    500, ex);
            }
            var rollbackFailed = false;
            try { await transaction.RollbackAsync(CancellationToken.None); }
            catch (Exception rollbackEx)
            {
                rollbackFailed = true;
                _maintenance.FaultAfterRollbackFailure();
                _logger?.LogCritical(rollbackEx,
                    "Failed to roll back failed full restore; maintenance is locked. Safety backup: {SafetyBackup}",
                    safetyFile ?? "(none)");
            }
            _db.ChangeTracker.Clear();
            if (readerEvidenceCommitAttempted)
            {
                // A thrown commit result cannot authorize success/retry, even
                // if a driver reports rollback success. Keep the live gate
                // closed for explicit recovery; the durable epoch and appended
                // revocations are atomic with the actual restored database.
                _maintenance.FaultAfterRollbackFailure();
                throw new BackupException("Standalone text reader restore commit outcome is unknown; maintenance is locked pending database recovery.", 500, ex);
            }
            if (rollbackFailed)
                throw new BackupException(
                    $"Restore failed and rollback also failed. Writes are locked until recovery. Safety backup: {safetyFile ?? "not created"}. Original error: {ex.Message}",
                    500, ex);
            if (!string.IsNullOrEmpty(safetyFile))
                _logger?.LogError(ex, "Full restore failed and was rolled back; safety backup: {SafetyBackup}", safetyFile);
            throw;
        }

        // 数据已提交。任务中心重载失败只降级为 warning，仍按恢复成功返回。
        if (_tasks is not null)
        {
            try { await _tasks.ReloadAfterRestoreAsync(); }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Full restore committed, but task registry reload failed");
                warnings.Add("Database restored, but task history could not be reloaded. Restart the server to refresh the task center.");
            }
        }
        _logger?.LogInformation("Full backup restored: {Rows} rows; safety={Safety}", total, safetyFile);
        return new BackupRestoreResult
        {
            RestoredRows = total,
            Tables = results,
            Warnings = warnings,
            SafetyBackupFile = safetyFile,
            TasksToReview = tasksToReview,
        };
    }

    private static async IAsyncEnumerable<Dictionary<string, object?>> ReadRowsAsync(
        ZipArchive archive,
        BackupDescriptor descriptor,
        BackupTableManifest manifest,
        BackupTable schema,
        byte[]? key,
        DecompressedBudget budget,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var posterBudget = StandalonePosterArchiveBudget.ForTable(schema);
        if (posterBudget != null && (manifest.Rows < 0 || manifest.Rows > posterBudget.MaxRows))
            throw new BackupException("Standalone poster archive row count exceeds limits.", 409);
        var entry = archive.GetEntry(manifest.Entry) ?? throw new BackupException($"Missing entry {manifest.Entry}");
        await using var compressed = entry.Open();
        await using var temporary = new FileStream(
            Path.Combine(Path.GetTempPath(), $"openlist-restore-{Guid.NewGuid():N}.json"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        string actualHash;
        using (var sha = SHA256.Create())
        {
            await using (var hashing = new CryptoStream(temporary, sha, CryptoStreamMode.Write, leaveOpen: true))
            {
                if (descriptor.Encrypted)
                {
                    if (string.IsNullOrWhiteSpace(manifest.Nonce)) throw new BackupException($"Missing table nonce: {manifest.Name}");
                    var plainBytes = await BackupCrypto.DecryptAsync(compressed, hashing, key!, manifest.Nonce, manifest.Name,
                        Math.Min(FullBackupFormat.MaxUncompressedBytes - budget.Total, posterBudget?.MaxTableBytes ?? long.MaxValue), ct);
                    budget.Add(plainBytes);
                }
                else
                {
                    await using var limited = new LimitedReadStream(compressed, budget, FullBackupFormat.MaxUncompressedBytes);
                    if (posterBudget == null) await limited.CopyToAsync(hashing, 64 * 1024, ct);
                    else
                    {
                        // Bound the actual uncompressed table independently,
                        // before the generic JSON iterator or its spool grows.
                        byte[] buffer = new byte[64 * 1024];
                        long written = 0;
                        while (true)
                        {
                            int n = await limited.ReadAsync(buffer.AsMemory(), ct);
                            if (n == 0) break;
                            if (written > posterBudget.MaxTableBytes - n)
                                throw new BackupException("Standalone poster archive table exceeds limits.", 409);
                            written += n;
                            await hashing.WriteAsync(buffer.AsMemory(0, n), ct);
                        }
                    }
                }
                await hashing.FlushFinalBlockAsync(ct);
            }
            actualHash = Convert.ToHexString(sha.Hash ?? []).ToLowerInvariant();
        }
        if (!string.Equals(actualHash, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new BackupException($"SHA-256 mismatch for {manifest.Name}.");
        temporary.Position = 0;

        if (posterBudget != null)
        {
            // Special bounded token/row pass before JsonElement materialization.
            await posterBudget.ScanAsync(temporary, ct);
            temporary.Position = 0;
        }
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = false };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var uniqueSeen = schema.UniqueIndexes
            .Select(_ => new HashSet<string>(StringComparer.Ordinal))
            .ToList();
        long count = 0;
        await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(temporary, options, ct))
        {
            if (element.ValueKind != JsonValueKind.Object) throw new BackupException($"Invalid row in {manifest.Name}");
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var columnName in manifest.Columns)
            {
                if (!element.TryGetProperty(columnName, out var value))
                    throw new BackupException($"Missing column {columnName} in {manifest.Name}");
                var column = schema.Columns.Single(c => c.Name == columnName);
                if (posterBudget != null && column.ClrType == typeof(byte[]))
                {
                    if (!element.TryGetProperty("LibraryId", out var library) || library.ValueKind != JsonValueKind.Number || !library.TryGetInt64(out var libraryId) ||
                        !element.TryGetProperty("ByteLength", out var length) || length.ValueKind != JsonValueKind.Number || !length.TryGetInt32(out var declared))
                        throw new BackupException("Standalone poster archive object identity or size is invalid.", 409);
                    row[columnName] = posterBudget.DecodeBytes(value, libraryId, declared);
                }
                else row[columnName] = BackupSchema.DecodeValue(column, value);
            }
            // Exact path shape applies to both origin kinds.
            // Check the decoded row both in preview and actual restore; never infer
            // a missing origin/path or defer an invalid archive to destructive DML.
            if (BackupSchema.ShortName(manifest.Name).Equals("media_items", StringComparison.OrdinalIgnoreCase) &&
                (row.GetValueOrDefault("WorkOrigin") is not int origin ||
                  !((origin==(int)MediaWorkOrigin.Directory && row.GetValueOrDefault("DirectoryPath") is string) ||
                    (origin==(int)MediaWorkOrigin.Standalone && row.GetValueOrDefault("DirectoryPath") is null or DBNull))))
                throw new BackupException("Media work origin/path shape is invalid.");
            posterBudget?.AcceptDecodedRow(row);
            var identity = EncodeKey(manifest.PrimaryKey.Select(k => row.GetValueOrDefault(k)));
            if (!seen.Add(identity)) throw new BackupException($"Duplicate primary key in {manifest.Name}: {identity}");
            for (var i = 0; i < schema.UniqueIndexes.Count; i++)
            {
                var keyColumns = schema.UniqueIndexes[i];
                // SQL 唯一索引允许任意多个 NULL；只有所有索引列均非 NULL 时才检查重复。
                if (keyColumns.Any(c => row.GetValueOrDefault(c) is null or DBNull)) continue;
                var unique = EncodeKey(keyColumns.Select(c => row.GetValueOrDefault(c)));
                if (!uniqueSeen[i].Add(unique))
                    throw new BackupException($"Duplicate unique key ({string.Join(", ", keyColumns)}) in {manifest.Name}.");
            }
            count++;
            yield return row;
        }

        if (count != manifest.Rows)
            throw new BackupException($"Row count mismatch for {manifest.Name}: expected {manifest.Rows}, actual {count}.");
    }

    private static string EncodeKey(IEnumerable<object?> values)
    {
        // 长度前缀避免分隔符本身出现在字符串值中时把两个不同元组编码成同一文本。
        var builder = new System.Text.StringBuilder();
        foreach (var value in values)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "\0";
            builder.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text).Append(';');
        }
        return builder.ToString();
    }

    private static object? GetRowValue(Dictionary<string, object?> row, string column) => row.GetValueOrDefault(column);

    private async Task<bool> HasUnfinishedTasksAsync(CancellationToken ct)
    {
        return await _db.BackgroundTasks.AnyAsync(t =>
            t.State == TaskState.Pending ||
            t.State == TaskState.Running ||
            t.State == TaskState.Canceling, ct);
    }

    private static ZipArchive OpenArchive(Stream stream)
    {
        try { return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException ex) { throw new BackupException("Invalid backup ZIP: " + ex.Message); }
    }

    private static BackupDescriptor ReadDescriptor(ZipArchive archive)
    {
        var entry = archive.GetEntry(FullBackupFormat.DescriptorEntry) ?? throw new BackupException("Backup descriptor is missing.");
        if (entry.Length > 64 * 1024) throw new BackupException("Backup descriptor is too large.");
        using var limited = new LimitedEntryStream(entry.Open(), 64 * 1024);
        using var reader = new StreamReader(limited, Encoding.UTF8);
        try
        {
            return JsonSerializer.Deserialize<BackupDescriptor>(reader.ReadToEnd(), BackupJson.Options) ?? throw new BackupException("Empty backup descriptor.");
        }
        catch (JsonException) { throw new BackupException("Invalid backup descriptor."); }
    }

    private static async Task<string> ReadManifestTextAsync(ZipArchive archive, CancellationToken ct)
    {
        var entry = archive.GetEntry(FullBackupFormat.ManifestEntry) ?? throw new BackupException("Backup manifest is missing.");
        if (entry.Length > 4 * 1024 * 1024) throw new BackupException("Backup manifest is too large.");
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 64 * 1024, leaveOpen: true);
        var text = await reader.ReadToEndAsync(ct);
        if (Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024)
            throw new BackupException("Backup manifest is too large.");
        return text;
    }

    private static BackupManifest DeserializeManifest(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<BackupManifest>(json, BackupJson.Options)
                ?? throw new BackupException("Empty backup manifest.");
        }
        catch (JsonException ex) { throw new BackupException("Invalid backup manifest.", innerException: ex); }
    }

    private static void VerifyManifestMac(ZipArchive archive, string manifestJson, byte[] key)
    {
        var entry = archive.GetEntry(FullBackupFormat.ManifestMacEntry)
            ?? throw new BackupException("Encrypted backup manifest authentication tag is missing.");
        if (entry.Length != 32) throw new BackupException("Invalid backup manifest authentication tag.");
        using var stream = entry.Open();
        var actual = new byte[32];
        var read = 0;
        while (read < actual.Length)
        {
            var n = stream.Read(actual, read, actual.Length - read);
            if (n == 0) break;
            read += n;
        }
        if (read != actual.Length) throw new BackupException("Invalid backup manifest authentication tag.");
        var expected = BackupCrypto.ComputeManifestMac(key, manifestJson);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            throw new BackupException("Backup manifest authentication failed; the manifest may have been tampered with.");
    }

    private static void ValidateArchiveEntries(ZipArchive archive, List<string> errors)
    {
        if (archive.Entries.Count > FullBackupFormat.MaxTableEntries + 4)
            errors.Add("Backup contains too many ZIP entries.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('/') || name.Contains('\\') ||
                name.Split('/').Any(part => part is "." or "..") ||
                !seen.Add(name))
            {
                errors.Add($"Unsafe or duplicate ZIP entry: {name}");
            }
        }
    }

    private static void NormalizeInterruptedTaskRow(
        Dictionary<string, object?> row,
        IReadOnlyList<BackupColumn> columns,
        List<BackupTaskReview>? tasksToReview = null)
    {
        var stateColumn = columns.FirstOrDefault(c => c.Name.Equals("State", StringComparison.OrdinalIgnoreCase));
        if (stateColumn is null || !row.TryGetValue(stateColumn.Name, out var value)) return;
        var state = Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        // 与启动恢复一致：Pending/Running/Canceling 的工作负载不会随备份恢复执行。
        if (state is 0 or 1 or 4)
        {
            const string message = "Interrupted by full backup restore; task cannot continue.";
            row[stateColumn.Name] = (int)TaskState.Errored;
            var endColumn = columns.FirstOrDefault(c => c.Name.Equals("EndTime", StringComparison.OrdinalIgnoreCase));
            var now = DateTimeOffset.UtcNow;
            if (endColumn is not null) row[endColumn.Name] = now;
            var completedColumn = columns.FirstOrDefault(c => c.Name.Equals("CompletedAt", StringComparison.OrdinalIgnoreCase));
            if (completedColumn is not null) row[completedColumn.Name] = now;
            var errorColumn = columns.FirstOrDefault(c => c.Name.Equals("Error", StringComparison.OrdinalIgnoreCase));
            if (errorColumn is not null) row[errorColumn.Name] = message;
            if (tasksToReview is not null)
            {
                string Text(string name) => columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    is { } column && row.GetValueOrDefault(column.Name) is { } cell
                    ? Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
                    : string.Empty;
                tasksToReview.Add(new BackupTaskReview
                {
                    Id = Text("Id"),
                    Name = Text("Name"),
                    Type = Text("Type"),
                    Message = message,
                });
            }
        }
    }

    private static string NormalizeProvider(string provider)
    {
        if (provider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("sqlite", StringComparison.OrdinalIgnoreCase)) return "sqlite";
        if (provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) ||
            provider.Contains("Postgre", StringComparison.OrdinalIgnoreCase)) return "postgresql";
        return provider.Trim();
    }

    private static string QuoteSqlLiteral(string value) => value.Replace("'", "''");

    private static void ValidateVersion(BackupDescriptor descriptor)
    {
        if (descriptor.Format != FullBackupFormat.Format || descriptor.Version < 1 || descriptor.Version > FullBackupFormat.Version)
            throw new BackupException("Unsupported backup format or version.");
        if (descriptor.Encrypted && (string.IsNullOrWhiteSpace(descriptor.Salt) || string.IsNullOrWhiteSpace(descriptor.Nonce) ||
            string.IsNullOrWhiteSpace(descriptor.PasswordVerifier) || descriptor.Iterations is null))
            throw new BackupException("Incomplete encryption metadata.");
    }

    private async Task ResetSequencesAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        if (_db.Database.IsSqlite()) return; // SQLite 在显式 id 插入后自动推进 sqlite_sequence。
        if (!_db.Database.IsNpgsql()) return;
        foreach (var table in BackupSchema.Included(_db))
        {
            if (table.PrimaryKey.Count != 1) continue;
            var pk = table.PrimaryKey[0];
            if (pk.ClrType != typeof(long) && pk.ClrType != typeof(int)) continue;
            await using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = $"SELECT pg_get_serial_sequence('{QuoteSqlLiteral(table.QualifiedName)}', '{QuoteSqlLiteral(pk.Name)}')";
            var sequence = (await query.ExecuteScalarAsync(ct)) as string;
            if (string.IsNullOrEmpty(sequence)) continue;
            await using var setval = connection.CreateCommand();
            setval.Transaction = transaction;
            setval.CommandText = $"SELECT setval('{QuoteSqlLiteral(sequence)}', COALESCE((SELECT MAX({BackupTable.Quote(pk.Name)}) FROM {table.QualifiedName}), 1), true)";
            await setval.ExecuteNonQueryAsync(ct);
        }
    }

    private static void WriteJsonEntry(ZipArchive zip, string name, object value)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new Utf8JsonWriter(stream);
        JsonSerializer.Serialize(writer, value, BackupJson.Options);
    }

    private static void WriteTextEntry(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(text);
    }

    private static void WriteBinaryEntry(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var stream = entry.Open();
        stream.Write(bytes);
    }
}

internal sealed class LimitedEntryStream : Stream
{
    private readonly Stream _inner;
    private readonly long _maxBytes;
    private long _read;

    public LimitedEntryStream(Stream inner, long maxBytes) { _inner = inner; _maxBytes = maxBytes; }
    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_read >= _maxBytes) throw new BackupException("Backup metadata entry exceeds its size limit.");
        var n = _inner.Read(buffer, offset, (int)Math.Min(count, _maxBytes - _read + 1));
        _read += n;
        if (_read > _maxBytes) throw new BackupException("Backup metadata entry exceeds its size limit.");
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class DecompressedBudget
{
    public long Total { get; private set; }

    public void Add(long bytes)
    {
        Total += bytes;
        if (Total > FullBackupFormat.MaxUncompressedBytes)
            throw new BackupException("Backup payload exceeds the 16 GiB total uncompressed-data safety limit.");
    }
}

internal sealed class LimitedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly DecompressedBudget _budget;
    private bool _disposed;

    public LimitedReadStream(Stream inner, DecompressedBudget budget, long maxTotal)
    {
        _inner = inner;
        _budget = budget;
        if (maxTotal != FullBackupFormat.MaxUncompressedBytes)
            throw new ArgumentOutOfRangeException(nameof(maxTotal));
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var allowed = Remaining(count);
        if (allowed == 0) return 0;
        var read = _inner.Read(buffer, offset, allowed);
        _budget.Add(read);
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var allowed = Remaining(count);
        if (allowed == 0) return 0;
        var read = await _inner.ReadAsync(buffer.AsMemory(offset, allowed), cancellationToken);
        _budget.Add(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var allowed = Remaining(buffer.Length);
        if (allowed == 0) return 0;
        var read = await _inner.ReadAsync(buffer[..allowed], cancellationToken);
        _budget.Add(read);
        return read;
    }

    private int Remaining(int requested)
    {
        var remaining = FullBackupFormat.MaxUncompressedBytes - _budget.Total;
        if (remaining <= 0)
            throw new BackupException("Backup payload exceeds the 16 GiB total uncompressed-data safety limit.");
        return (int)Math.Min(requested, remaining);
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing) _inner.Dispose();
            _disposed = true;
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            await _inner.DisposeAsync();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}

internal static class BackupPreviewExtensions
{
    public static void CanRestoreAfterValidation(this BackupPreview preview)
    {
        // CanRestore 是计算属性；此方法仅保留显式校验完成语义，不修改结果。
        _ = preview.CanRestore;
    }
}
