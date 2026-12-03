namespace OpenList.Core.Drivers;

/// <summary>
/// 驱动侧云离线下载能力（115 / PikPak 等）。
/// <para>
/// 对齐 Go 参考实现：离线下载工具本身只做编排，真正的「提交 / 查询 / 删除云任务」
/// 由对应存储驱动完成 —— 驱动的登录态、目录 id 解析都在驱动内部，工具层只需给出
/// 一个云端目录路径。
/// </para>
/// </summary>
public interface IOfflineDownloadDriver
{
    /// <summary>
    /// 在 <paramref name="dirPath"/>（完整 VFS 路径）下提交一个离线下载任务，返回云侧任务信息。
    /// </summary>
    /// <param name="url">磁力 / http / ed2k 等下载地址。</param>
    /// <param name="dirPath">云端接收目录（完整 VFS 路径，驱动内部解析为目录 id）。</param>
    /// <param name="name">可选任务名（PikPak 支持，115 忽略）。</param>
    /// <param name="ct">取消令牌。</param>
    Task<OfflineDownloadTaskInfo> AddOfflineTaskAsync(
        string url, string dirPath, string name, CancellationToken ct = default);

    /// <summary>列出当前账号的离线下载任务。</summary>
    Task<IReadOnlyList<OfflineDownloadTaskInfo>> ListOfflineTasksAsync(CancellationToken ct = default);

    /// <summary>删除离线任务（<paramref name="deleteFiles"/> 表示是否同时删除产物）。</summary>
    Task DeleteOfflineTasksAsync(
        IReadOnlyList<string> taskIds, bool deleteFiles, CancellationToken ct = default);
}

/// <summary>
/// 云离线任务快照，供工具层轮询与进度展示。
/// </summary>
public sealed class OfflineDownloadTaskInfo
{
    /// <summary>云侧任务 id（115 为 info_hash，PikPak 为 task.id）。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>完成后的云端文件/目录 id，可为空。</summary>
    public string? FileId { get; set; }

    /// <summary>任务名，可为空。</summary>
    public string? Name { get; set; }

    /// <summary>总字节数。</summary>
    public long Size { get; set; }

    /// <summary>进度（0–100）。</summary>
    public double Progress { get; set; }

    /// <summary>状态：pending / running / complete / error。</summary>
    public string State { get; set; } = "pending";

    /// <summary>错误信息，可为空。</summary>
    public string? Error { get; set; }
}
