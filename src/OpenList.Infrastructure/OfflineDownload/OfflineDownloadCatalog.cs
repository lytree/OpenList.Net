using OpenList.Core.Interfaces;

namespace OpenList.Infrastructure.OfflineDownload;

/// <summary>
/// Maps offline download tool keys to task types.
/// Keys: simplehttp / aria2 / qbit / transmission / thunder / 115 / pikpak.
/// </summary>
public static class OfflineDownloadCatalog
{
    public const string SimpleHttp = "simplehttp";

    /// <summary>Normalize the tool name from a request; returns false for unknown tools.</summary>
    public static bool TryNormalize(string? tool, out string key)
    {
        var lower = (tool ?? "").Trim().ToLowerInvariant();
        key = lower switch
        {
            "" or "simplehttp" or "simple_http" or "simple" => SimpleHttp,
            "aria2" => "aria2",
            "qbit" or "qbittorrent" => "qbit",
            "transmission" => "transmission",
            "thunder" => "thunder",
            "115" or "115 cloud" or "115cloud" => "115",
            "pikpak" => "pikpak",
            _ => "",
        };
        return key.Length > 0;
    }

    /// <summary>Tool key to (download task type, transfer task type).</summary>
    public static (TaskType Down, TaskType Transfer) TypesFor(string key) => key switch
    {
        "aria2" => (TaskType.Aria2Down, TaskType.Aria2Transfer),
        "qbit" => (TaskType.QbitDown, TaskType.QbitTransfer),
        "transmission" => (TaskType.TransmissionDown, TaskType.TransmissionTransfer),
        "thunder" => (TaskType.ThunderDown, TaskType.ThunderTransfer),
        "115" => (TaskType.Pan115Down, TaskType.Pan115Transfer),
        "pikpak" => (TaskType.PikPakDown, TaskType.PikPakTransfer),
        _ => (TaskType.OfflineDownload, TaskType.OfflineDownloadTransfer),
    };

    /// <summary>Whether the task type is a download-phase task.</summary>
    public static bool IsDownloadType(TaskType type) => type is
        TaskType.OfflineDownload or TaskType.Aria2Down or TaskType.QbitDown or
        TaskType.TransmissionDown or TaskType.ThunderDown or TaskType.Pan115Down or TaskType.PikPakDown;

    /// <summary>Whether the task type is a transfer-phase task.</summary>
    public static bool IsTransferType(TaskType type) => type is
        TaskType.OfflineDownloadTransfer or TaskType.Aria2Transfer or TaskType.QbitTransfer or
        TaskType.TransmissionTransfer or TaskType.ThunderTransfer or TaskType.Pan115Transfer or TaskType.PikPakTransfer;

    /// <summary>Tool key for a download task type.</summary>
    public static string KeyForDownload(TaskType type) => type switch
    {
        TaskType.Aria2Down => "aria2",
        TaskType.QbitDown => "qbit",
        TaskType.TransmissionDown => "transmission",
        TaskType.ThunderDown => "thunder",
        TaskType.Pan115Down => "115",
        TaskType.PikPakDown => "pikpak",
        _ => SimpleHttp,
    };

    /// <summary>Tool key for a transfer task type.</summary>
    public static string KeyForTransfer(TaskType type) => type switch
    {
        TaskType.Aria2Transfer => "aria2",
        TaskType.QbitTransfer => "qbit",
        TaskType.TransmissionTransfer => "transmission",
        TaskType.ThunderTransfer => "thunder",
        TaskType.Pan115Transfer => "115",
        TaskType.PikPakTransfer => "pikpak",
        _ => SimpleHttp,
    };
}
