using System.Text.Json;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>Shared JSON helpers for task payload and checkpoint snapshots.</summary>
public static class TaskRecoveryJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Stage(string stage) => Serialize(new { stage });
}

/// <summary>Payload for copy and move tasks.</summary>
public sealed class CopyMovePayload
{
    public int Version { get; set; } = 1;
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationDir { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public bool Merge { get; set; }
    public bool Overwrite { get; set; }
}

/// <summary>Payload for offline download (download phase) tasks.</summary>
public sealed class OfflineDownloadPayload
{
    public int Version { get; set; } = 1;
    public string ToolKey { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string WorkDir { get; set; } = string.Empty;
    public string DestPath { get; set; } = string.Empty;
    public int DeletePolicy { get; set; }
    public bool Streaming { get; set; }
    public OfflineMediaTarget? MediaTarget { get; set; }
    public long OwnerId { get; set; }
}

/// <summary>One file entry of an offline transfer task.</summary>
public sealed class TransferFileEntry
{
    public string Local { get; set; } = string.Empty;
    public string Relative { get; set; } = string.Empty;
    public long Size { get; set; }
}

/// <summary>Payload for offline download (transfer phase) tasks.</summary>
public sealed class OfflineTransferPayload
{
    public int Version { get; set; } = 1;
    public string WorkDir { get; set; } = string.Empty;
    public string DestPath { get; set; } = string.Empty;
    public int DeletePolicy { get; set; }
    public long OwnerId { get; set; }
    public OfflineMediaTarget? MediaTarget { get; set; }
    public List<TransferFileEntry> Files { get; set; } = [];
}
