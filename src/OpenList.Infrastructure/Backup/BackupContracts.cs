using System.Text.Json.Serialization;

namespace OpenList.Infrastructure.Backup;

/// <summary>完整逻辑备份的格式常量与上限。</summary>
public static class FullBackupFormat
{
    public const string Format = "openlist-net-full-backup";
    public const int Version = 1;
    public const string ManifestEntry = "manifest.json";
    public const string ManifestMacEntry = "manifest.mac";
    public const string DescriptorEntry = "backup.json";
    public const string PayloadEntry = "payload.bin";
    public const string TableEntryPrefix = "tables/";
    public const int Pbkdf2Iterations = 210_000;
    public const int SaltSize = 16;
    public const int NonceSize = 12;
    public const int KeySize = 32;
    public const int TagSize = 16;
    public const int ChunkSize = 64 * 1024;

    /// <summary>上传的外层 ZIP 最大 4 GiB；表数据在读取时另有单表/总量限制。</summary>
    public const long MaxArchiveBytes = 4L * 1024 * 1024 * 1024;
    public const long MaxUncompressedBytes = 16L * 1024 * 1024 * 1024;
    public const int MaxTableEntries = 1_000;
}

public sealed class BackupDescriptor
{
    public string Format { get; set; } = FullBackupFormat.Format;
    public int Version { get; set; } = FullBackupFormat.Version;
    public string CreatedAt { get; set; } = string.Empty;
    public bool Encrypted { get; set; }
    public string? Kdf { get; set; }
    public int? Iterations { get; set; }
    public string? Salt { get; set; }
    public string? Nonce { get; set; }
    public int? ChunkSize { get; set; }
    public string? PasswordVerifier { get; set; }
}

public sealed class BackupManifest
{
    public string Format { get; set; } = FullBackupFormat.Format;
    public int Version { get; set; } = FullBackupFormat.Version;
    public string AppVersion { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public List<string> Migrations { get; set; } = [];
    public List<BackupTableManifest> Tables { get; set; } = [];
    public List<string> ExcludedTables { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public sealed class BackupTableManifest
{
    public string Name { get; set; } = string.Empty;
    public string Entry { get; set; } = string.Empty;
    public string ClrType { get; set; } = string.Empty;
    public List<string> Columns { get; set; } = [];
    public List<string> PrimaryKey { get; set; } = [];
    public string? Nonce { get; set; }
    public long Rows { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class BackupPreview
{
    public string Format { get; set; } = string.Empty;
    public int Version { get; set; }
    public string AppVersion { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public bool Encrypted { get; set; }
    public long TotalRows { get; set; }
    public List<BackupTablePreview> Tables { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public bool CanRestore => Errors.Count == 0;
}

public sealed class BackupTablePreview
{
    public string Name { get; set; } = string.Empty;
    public long Rows { get; set; }
}

public sealed class BackupRestoreResult
{
    public long RestoredRows { get; set; }
    public List<BackupTablePreview> Tables { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string? SafetyBackupFile { get; set; }
}

public sealed class BackupExportRequest
{
    [JsonPropertyName("password")]
    public string? Password { get; set; }
}

public sealed class BackupException : Exception
{
    public BackupException(string message, int statusCode = 400, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
