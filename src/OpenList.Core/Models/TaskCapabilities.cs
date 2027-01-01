using OpenList.Core.Interfaces;

namespace OpenList.Core.Models;

/// <summary>
/// E1 任务能力表：声明每类后台任务当前实际支持的操作（暂停 / 继续 / 取消 / 重试 / 重启恢复）。
/// <para>
/// 数据同时供 <c>GET /api/task/capabilities</c> 与文档使用，避免前端按类型猜测按钮。
/// 能力以当前实现为准：所有类型都不支持暂停 / 继续；复制、移动与离线下载支持重启对账，
/// 其余类型重启后只能重新发起。
/// </para>
/// </summary>
public static class TaskCapabilities
{
    /// <summary>类型 → 接口 snake_case 别名。</summary>
    public static readonly IReadOnlyDictionary<TaskType, string> Keys = new Dictionary<TaskType, string>
    {
        [TaskType.Copy] = "copy",
        [TaskType.Upload] = "upload",
        [TaskType.Transfer] = "transfer",
        [TaskType.Download] = "download",
        [TaskType.Decompress] = "decompress",
        [TaskType.DecompressUpload] = "decompress_upload",
        [TaskType.Move] = "move",
        [TaskType.OfflineDownload] = "offline_download",
        [TaskType.OfflineDownloadTransfer] = "offline_download_transfer",
        [TaskType.Aria2Down] = "aria2_down",
        [TaskType.Aria2Transfer] = "aria2_transfer",
        [TaskType.QbitDown] = "qbit_down",
        [TaskType.QbitTransfer] = "qbit_transfer",
        [TaskType.TransmissionDown] = "transmission_down",
        [TaskType.TransmissionTransfer] = "transmission_transfer",
        [TaskType.ThunderDown] = "thunder_down",
        [TaskType.ThunderTransfer] = "thunder_transfer",
        [TaskType.Pan115Down] = "115_down",
        [TaskType.Pan115Transfer] = "115_transfer",
        [TaskType.PikPakDown] = "pikpak_down",
        [TaskType.PikPakTransfer] = "pikpak_transfer",
        [TaskType.PluginDownload] = "plugin_download",
    };

    /// <summary>全部类型的能力声明。</summary>
    public static readonly IReadOnlyList<TaskCapabilityInfo> All = Build();

    /// <summary>按类型取能力声明。</summary>
    public static TaskCapabilityInfo For(TaskType type)
        => All.FirstOrDefault(c => c.Type == type) ?? new TaskCapabilityInfo { Type = type, Key = type.ToString().ToLowerInvariant() };

    private static List<TaskCapabilityInfo> Build()
    {
        var list = new List<TaskCapabilityInfo>();
        foreach (var type in Enum.GetValues<TaskType>())
        {
            var (reconcile, retry, cancel) = type switch
            {
                TaskType.Copy => ("auto", true, true),
                TaskType.PluginDownload => ("confirm", true, true),
                TaskType.Move => ("confirm", true, true),
                TaskType.OfflineDownload => ("confirm", true, true),
                TaskType.OfflineDownloadTransfer => ("auto", true, true),
                TaskType.Aria2Down or TaskType.QbitDown or TaskType.TransmissionDown
                    or TaskType.ThunderDown or TaskType.Pan115Down or TaskType.PikPakDown => ("auto", true, true),
                TaskType.Aria2Transfer or TaskType.QbitTransfer or TaskType.TransmissionTransfer
                    or TaskType.ThunderTransfer or TaskType.Pan115Transfer or TaskType.PikPakTransfer => ("auto", true, true),
                _ => ("none", true, true),
            };
            list.Add(new TaskCapabilityInfo
            {
                Type = type,
                Key = Keys.TryGetValue(type, out var key) ? key : type.ToString().ToLowerInvariant(),
                CanPause = false,
                CanResume = false,
                CanCancel = cancel,
                CanRetry = retry,
                Reconcile = reconcile,
            });
        }
        return list;
    }
}
