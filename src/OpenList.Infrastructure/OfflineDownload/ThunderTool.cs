using OpenList.Core.Interfaces;
using OpenList.Core.Models;

namespace OpenList.Infrastructure.OfflineDownload;

/// <summary>
/// 迅雷云离线下载工具（最小实现，仅 refresh_token 登录）。
/// <para>
/// 与 aria2/qBittorrent/Transmission 不同，迅雷的下载发生在云端：提交任务后产物落在
/// 迅雷云盘，服务器需要再把它取回本地临时目录，随后照常走 transfer 上传进目标存储。
/// 这段「取回」由 <see cref="IOfflineDownloadFetcher"/> 表达，编排在
/// <c>OfflineDownloadService.RunDownloadAsync</c> 里调用。
/// </para>
/// <para>
/// 协议对齐 Go 参考实现 <c>drivers/thunder</c> + <c>internal/offline_download/thunder</c>。
/// 使用私有 API，未在真实账号上验证，可能受会员/风控/接口变更影响。
/// </para>
/// </summary>
public sealed class ThunderTool : IOfflineDownloadTool, IOfflineDownloadFetcher
{
    private const string PhaseComplete = "PHASE_TYPE_COMPLETE";
    private const string PhaseError = "PHASE_TYPE_ERROR";

    private readonly ThunderApiClient _api;
    private readonly string _parentId;

    /// <summary>
    /// 创建迅雷离线下载适配器。
    /// </summary>
    /// <param name="http">HTTP 客户端。</param>
    /// <param name="refreshToken">设置项 <c>thunder_refresh_token</c>。</param>
    /// <param name="deviceId">设置项 <c>thunder_device_id</c>（可空）。</param>
    /// <param name="parentId">迅雷云侧接收任务的目录 id（空 = 根目录）。</param>
    /// <param name="loadLatestRefreshToken">续期前重新读取设置。</param>
    /// <param name="persistRefreshToken">续期后回写设置。</param>
    public ThunderTool(
        HttpClient http,
        string refreshToken,
        string deviceId,
        string parentId,
        Func<Task<string>>? loadLatestRefreshToken = null,
        Func<string, Task>? persistRefreshToken = null)
    {
        _api = new ThunderApiClient(http, refreshToken, deviceId, loadLatestRefreshToken, persistRefreshToken);
        _parentId = parentId ?? "";
    }

    /// <inheritdoc/>
    public string Name => "Thunder";

    /// <inheritdoc/>
    public bool Enabled => _api.HasCredentials;

    public async Task<bool?> ProbeAsync(CancellationToken ct)
    {
        if (!Enabled) return false;
        await _api.ProbeAsync(ct);
        return true;
    }

    /// <inheritdoc/>
    public async Task<Resp<string>> AddDownloadAsync(string url, string downloadDir, CancellationToken ct = default)
    {
        // 云侧任务不写 downloadDir；产物由 FetchAsync 取回到服务层指定的临时目录。
        try
        {
            var id = await _api.AddOfflineTaskAsync(url, _parentId, ct);
            return Resp<string>.Ok(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Resp<string>.Fail(ex.Message, RespCodes.InternalError);
        }
    }

    /// <inheritdoc/>
    public async Task<Resp> CancelAsync(string taskId, CancellationToken ct = default)
    {
        try
        {
            await _api.DeleteOfflineTaskAsync(taskId, ct);
            return Resp.Ok();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Resp.Fail(ex.Message, RespCodes.InternalError);
        }
    }

    /// <inheritdoc/>
    public async Task<Resp<OfflineDownloadStatus>> GetStatusAsync(
        string taskId, CancellationToken ct = default)
    {
        try
        {
            var task = await FindTaskAsync(taskId, ct);
            if (task is null)
            {
                // 工具侧已没有该任务（被删/过期）：继续轮询只会耗到超时，直接报 unknown。
                return Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
                {
                    State = "unknown",
                    Error = "thunder offline task not found",
                });
            }

            var st = new OfflineDownloadStatus
            {
                State = MapPhase(task.Phase),
                Error = task.Phase == PhaseError ? task.Message : null,
            };
            if (long.TryParse(task.FileSize, out var total) && total > 0)
            {
                st.Total = total;
                st.Downloaded = total * Math.Clamp(task.Progress, 0, 100) / 100;
            }
            return Resp<OfflineDownloadStatus>.Ok(st);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Resp<OfflineDownloadStatus>.Fail(ex.Message, RespCodes.InternalError);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> FetchAsync(
        string taskId, string targetDir,
        IProgress<TaskProgress> progress, CancellationToken ct = default)
    {
        var task = await FindTaskAsync(taskId, ct)
            ?? throw new ThunderApiException("thunder offline task not found");
        if (string.IsNullOrWhiteSpace(task.FileId))
            throw new ThunderApiException("thunder offline task has no file_id");

        var root = await _api.GetFileAsync(task.FileId, ct);
        var items = new List<(ThunderFile File, string Relative)>();
        if (root.IsFolder)
        {
            // 保留任务文件夹名（BT 多文件），避免不同任务的文件在目标目录里互相覆盖。
            var rootName = SafeName(root.Name);
            await CollectFolderAsync(root.Id, rootName, items, 0, ct);
        }
        else
        {
            items.Add((root, SafeName(root.Name)));
        }
        if (items.Count == 0)
            throw new ThunderApiException("thunder offline task produced no files");

        if (items.Select(x => x.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new ThunderApiException("duplicate local paths in thunder task");
        Directory.CreateDirectory(targetDir);
        var totalBytes = items.Sum(x => x.File.SizeBytes);
        long done = 0;
        progress.Report(new TaskProgress { Current = 0, Total = totalBytes });

        var localPaths = new List<string>(items.Count);
        foreach (var (file, relative) in items)
        {
            ct.ThrowIfCancellationRequested();
            var local = Path.GetFullPath(Path.Combine(targetDir, relative));
            var parent = Path.GetDirectoryName(local);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            if (File.Exists(local))
            {
                if (!long.TryParse(file.Size, out var size) || new FileInfo(local).Length != size)
                    throw new ThunderApiException("existing thunder file cannot be verified");
                done += size;
                localPaths.Add(local);
                progress.Report(new TaskProgress { Current = done, Total = totalBytes });
                continue;
            }

            var link = file.WebContentLink;
            if (string.IsNullOrWhiteSpace(link))
            {
                var detail = await _api.GetFileAsync(file.Id, ct);
                link = detail.WebContentLink;
            }
            if (string.IsNullOrWhiteSpace(link))
                throw new ThunderApiException($"thunder file has no download link: {file.Name}");

            var baseDone = done;
            // 仅在流关闭并核对长度后发布到任务目录，恢复时不会把半个文件当作成品。
            var partial = local + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await _api.DownloadToAsync(link, partial, n =>
                    progress.Report(new TaskProgress { Current = baseDone + n, Total = totalBytes }), ct);
                var length = new FileInfo(partial).Length;
                if (long.TryParse(file.Size, out var expected) && length != expected)
                    throw new ThunderApiException("thunder download size mismatch");
                File.Move(partial, local);
                done = baseDone + length;
            }
            finally
            {
                if (File.Exists(partial)) File.Delete(partial);
            }
            progress.Report(new TaskProgress { Current = done, Total = totalBytes });
            localPaths.Add(local);
        }
        return localPaths;
    }

    private async Task<ThunderOfflineTask?> FindTaskAsync(string taskId, CancellationToken ct)
    {
        var tasks = await _api.ListOfflineTasksAsync(ct);
        return tasks.FirstOrDefault(t => t.Id == taskId);
    }

    private async Task CollectFolderAsync(
        string folderId, string relativeDir,
        List<(ThunderFile File, string Relative)> sink, int depth, CancellationToken ct)
    {
        if (depth > 20)
            throw new ThunderApiException("thunder folder nesting is too deep");

        var children = await _api.ListFilesAsync(folderId, ct);
        foreach (var child in children)
        {
            var relative = Path.Combine(relativeDir, SafeName(child.Name));
            if (child.IsFolder)
                await CollectFolderAsync(child.Id, relative, sink, depth + 1, ct);
            else
                sink.Add((child, relative));
        }
    }

    private static string MapPhase(string phase) => phase switch
    {
        PhaseComplete => "complete",
        PhaseError => "error",
        _ => "running",
    };

    /// <summary>
    /// 清洗云端文件名：只取最后一段并替换本机非法字符，避免 <c>..</c> 或盘符穿越。
    /// </summary>
    private static string SafeName(string? name)
    {
        var trimmed = Path.GetFileName((name ?? "").Trim());
        if (string.IsNullOrEmpty(trimmed) || trimmed is "." or "..") return "download.bin";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = trimmed.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        }
        return new string(chars);
    }
}
