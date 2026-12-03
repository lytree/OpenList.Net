using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Vfs;

namespace OpenList.Infrastructure.OfflineDownload;

/// <summary>
/// 云盘离线下载工具（115 / PikPak 共用）。
/// <para>
/// 对齐 Go 参考实现：工具不直接调云 API，而是把「提交 / 查询 / 删除」交给挂载在
/// <c>115_temp_dir</c> / <c>pikpak_temp_dir</c> 上的驱动（<see cref="IOfflineDownloadDriver"/>），
/// 并在该目录下为每个任务建一个独立子目录。任务完成后由本工具把子目录里的产物
/// 取回本地临时目录，后续照常走 <c>OfflineDownloadService</c> 的 transfer 阶段。
/// </para>
/// </summary>
public sealed class CloudOfflineTool : IOfflineDownloadTool, IOfflineDownloadFetcher
{
    private const string TaskSeparator = "#";

    private static readonly User SystemUser = User.System("offline-download");

    private readonly string _tempDir;
    private readonly MountService _mount;
    private readonly Func<IFileSystemService> _fsFactory;

    /// <summary>
    /// 构造云离线工具。
    /// </summary>
    /// <param name="name">工具名（115 Cloud / PikPak）。</param>
    /// <param name="tempDir">云端临时目录（完整 VFS 路径，来自相应设置项）。</param>
    /// <param name="mount">挂载服务，用于定位临时目录所在的驱动。</param>
    /// <param name="fsFactory">按需创建文件系统服务（scoped）。</param>
    public CloudOfflineTool(
        string name, string tempDir, MountService mount, Func<IFileSystemService> fsFactory)
    {
        Name = name;
        _tempDir = tempDir;
        _mount = mount;
        _fsFactory = fsFactory;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public bool Enabled => !string.IsNullOrWhiteSpace(_tempDir) && Resolve().Offline is not null;

    /// <inheritdoc />
    public async Task<Resp<string>> AddDownloadAsync(
        string url, string downloadDir, CancellationToken ct = default)
    {
        var (driver, offline) = Resolve();
        if (driver is null || offline is null)
            return Resp<string>.Fail($"离线下载工具 {Name} 未配置：请把临时目录指向对应的云盘挂载");

        var sub = "ol-" + Guid.NewGuid().ToString("N")[..12];
        var cloudDir = CombineVfs(_tempDir, sub);
        var fs = _fsFactory();

        var mkdir = await fs.MkdirAsync(cloudDir, SystemUser, ct).ConfigureAwait(false);
        if (mkdir.Code != 200)
            return Resp<string>.Fail($"创建云端临时目录失败: {mkdir.Message}", mkdir.Code);

        try
        {
            var task = await offline.AddOfflineTaskAsync(url, cloudDir, string.Empty, ct)
                .ConfigureAwait(false);
            return Resp<string>.Ok(EncodeTaskId(task.Id, sub));
        }
        catch (Exception ex)
        {
            // 提交失败时清掉刚建的目录，避免云端残留空目录。
            try { await fs.RemoveAsync([cloudDir], SystemUser, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 尽力而为 */ }
            return Resp<string>.Fail(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<Resp> CancelAsync(string taskId, CancellationToken ct = default)
    {
        var (_, offline) = Resolve();
        if (offline is null)
            return Resp.Fail($"离线下载工具 {Name} 未配置");

        var decoded = DecodeTaskId(taskId);
        if (decoded is null) return Resp.Fail("无效的任务 id", RespCodes.BadRequest);

        try
        {
            await offline.DeleteOfflineTasksAsync([decoded.Value.Id], false, ct).ConfigureAwait(false);
            return Resp.Ok();
        }
        catch (Exception ex)
        {
            return Resp.Fail(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<Resp<OfflineDownloadStatus>> GetStatusAsync(
        string taskId, CancellationToken ct = default)
    {
        var (_, offline) = Resolve();
        if (offline is null)
            return Resp<OfflineDownloadStatus>.Fail($"离线下载工具 {Name} 未配置");

        var decoded = DecodeTaskId(taskId);
        if (decoded is null)
            return Resp<OfflineDownloadStatus>.Fail("无效的任务 id", RespCodes.BadRequest);

        try
        {
            var tasks = await offline.ListOfflineTasksAsync(ct).ConfigureAwait(false);
            var task = tasks.FirstOrDefault(t => t.Id == decoded.Value.Id);
            if (task is null)
            {
                return Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
                {
                    State = "unknown",
                    Error = "the task has been deleted",
                });
            }

            return Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
            {
                State = task.State,
                Total = task.Size,
                Downloaded = (long)(task.Size * Math.Clamp(task.Progress, 0, 100) / 100.0),
                Error = task.Error,
            });
        }
        catch (Exception ex)
        {
            return Resp<OfflineDownloadStatus>.Fail(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FetchAsync(
        string taskId,
        string targetDir,
        IProgress<TaskProgress> progress,
        CancellationToken ct = default)
    {
        var (driver, _) = Resolve();
        var decoded = DecodeTaskId(taskId)
                      ?? throw new InvalidOperationException("无效的任务 id");
        if (driver?.System is null)
            throw new InvalidOperationException($"离线下载工具 {Name} 未配置");

        var cloudDir = CombineVfs(_tempDir, decoded.SubDir);
        var relBase = _mount.ToDriverRelativePath(cloudDir);
        var basePath = new UPath(relBase);
        var system = driver.System;

        if (!system.DirectoryExists(basePath))
            throw new InvalidOperationException($"云端临时目录不存在: {cloudDir}");

        var items = system
            .EnumerateItems(basePath, SearchDepth.AllDirectories)
            .Where(i => !i.IsDirectory)
            .ToList();
        if (items.Count == 0)
            throw new InvalidOperationException("云端临时目录中没有可下载的文件");

        var total = items.Sum(i => i.Length);
        long current = 0;
        var results = new List<string>(items.Count);
        var baseText = basePath.ToString();

        Directory.CreateDirectory(targetDir);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            var itemText = item.Path.ToString();
            var rel = itemText.StartsWith(baseText, StringComparison.Ordinal)
                ? itemText[baseText.Length..]
                : itemText;
            rel = rel.TrimStart('/').Replace('\\', '/');
            if (string.IsNullOrEmpty(rel) || rel.Split('/').Any(s => s is ".." or "."))
                continue;

            var localPath = Path.GetFullPath(Path.Combine(
                targetDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            var targetRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar)
                             + Path.DirectorySeparatorChar;
            if (!localPath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            await using (var src = system.OpenFile(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            await using (var dst = File.Create(localPath))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    current += read;
                    progress.Report(new TaskProgress { Current = current, Total = total });
                }
            }
            results.Add(localPath);
        }

        if (results.Count == 0)
            throw new InvalidOperationException("云端临时目录中没有可下载的文件");

        // 产物已取回本地，清理云端临时子目录（尽力而为）。
        try
        {
            var fs = _fsFactory();
            await fs.RemoveAsync([cloudDir], SystemUser, CancellationToken.None).ConfigureAwait(false);
        }
        catch { /* 云端清理失败不影响任务结果 */ }

        return results;
    }

    private (OpenList.Core.Drivers.Base.DriverBase? Driver, IOfflineDownloadDriver? Offline) Resolve()
    {
        if (string.IsNullOrWhiteSpace(_tempDir)) return (null, null);
        var driver = _mount.FindDriverForPath(_tempDir);
        return driver is IOfflineDownloadDriver offline ? (driver, offline) : (driver, null);
    }

    private static string EncodeTaskId(string id, string subDir)
        => id + TaskSeparator + subDir;

    private static (string Id, string SubDir)? DecodeTaskId(string taskId)
    {
        var index = taskId.LastIndexOf(TaskSeparator, StringComparison.Ordinal);
        if (index <= 0 || index == taskId.Length - 1) return null;
        return (taskId[..index], taskId[(index + 1)..]);
    }

    private static string CombineVfs(string parent, string child)
        => parent.TrimEnd('/') + "/" + child.TrimStart('/');
}
