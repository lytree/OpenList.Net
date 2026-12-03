using System.Globalization;
using System.Text.Json;
using OpenList.Core.Drivers;

namespace OpenList.Drivers.Cloud.PikPak;

/// <summary>
/// PikPak 云离线下载（移植自 Go <c>internal/offline_download/pikpak</c>）。
/// <para>
/// 添加任务即创建 <c>upload_type=UPLOAD_TYPE_URL</c> 的文件；进度通过
/// <c>/drive/v1/tasks?type=offline</c> 轮询，任务 id 为云侧 <c>task.id</c>。
/// </para>
/// </summary>
public sealed partial class PikPakDriver : IOfflineDownloadDriver
{
    private const string OfflineTaskFilter =
        "{\"phase\":{\"in\":\"PHASE_TYPE_RUNNING,PHASE_TYPE_ERROR,PHASE_TYPE_COMPLETE,PHASE_TYPE_PENDING\"}}";

    /// <inheritdoc />
    public async Task<OfflineDownloadTaskInfo> AddOfflineTaskAsync(
        string url, string dirPath, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("离线下载地址不能为空", nameof(url));

        var parentId = await ResolveFolderIdAsync(dirPath, ct).ConfigureAwait(false);
        var body = new
        {
            kind = "drive#file",
            name = name ?? string.Empty,
            upload_type = "UPLOAD_TYPE_URL",
            url = new { url },
            parent_id = parentId,
            folder_type = string.Empty,
        };

        using var req = await AuthorizedAsync(
            HttpMethod.Post, $"{ApiUrl}/drive/v1/files", body, ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = ParseJson(text, "提交离线下载任务");
        var root = doc.RootElement;

        // 添加离线下载响应形如 { "task": { "id": "..." } }；
        // 个别版本直接返回 file 对象，因此再兜底读顶层 id。
        if (root.TryGetProperty("task", out var task) && task.ValueKind == JsonValueKind.Object)
        {
            var taskId = Str(task, "id");
            if (!string.IsNullOrEmpty(taskId))
            {
                return new OfflineDownloadTaskInfo
                {
                    Id = taskId,
                    FileId = Str(task, "file_id"),
                    Name = Str(task, "name") ?? name,
                    Size = ParseLong(Str(task, "file_size")),
                    Progress = task.TryGetProperty("progress", out var p) && p.TryGetInt64(out var n) ? n : 0,
                    State = MapState(Str(task, "phase")),
                };
            }
        }

        var fallbackId = Str(root, "id");
        if (!string.IsNullOrEmpty(fallbackId))
        {
            return new OfflineDownloadTaskInfo
            {
                Id = fallbackId,
                FileId = fallbackId,
                Name = Str(root, "name") ?? name,
                Size = ParseLong(Str(root, "size")),
                State = "pending",
            };
        }

        throw new InvalidOperationException($"PikPak 添加离线任务失败: {text}");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OfflineDownloadTaskInfo>> ListOfflineTasksAsync(CancellationToken ct = default)
    {
        var list = new List<OfflineDownloadTaskInfo>();
        var pageToken = string.Empty;

        for (var page = 0; page < 20; page++)
        {
            var url = $"{ApiUrl}/drive/v1/tasks?type=offline&thumbnail_size=SIZE_SMALL" +
                      "&limit=10000&with=reference_resource" +
                      $"&filters={Uri.EscapeDataString(OfflineTaskFilter)}" +
                      (string.IsNullOrEmpty(pageToken) ? string.Empty : $"&page_token={Uri.EscapeDataString(pageToken)}");

            using var req = await AuthorizedAsync(HttpMethod.Get, url, null, ct).ConfigureAwait(false);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"PikPak 查询离线任务失败: {text}");

            using var doc = ParseJson(text, "查询离线下载任务");
            var root = doc.RootElement;

            if (root.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
            {
                foreach (var task in tasks.EnumerateArray())
                {
                    var id = Str(task, "id");
                    if (string.IsNullOrEmpty(id)) continue;

                    var phase = Str(task, "phase");
                    var state = MapState(phase);
                    list.Add(new OfflineDownloadTaskInfo
                    {
                        Id = id,
                        FileId = Str(task, "file_id"),
                        Name = Str(task, "name") ?? Str(task, "file_name"),
                        Size = ParseLong(Str(task, "file_size")),
                        Progress = task.TryGetProperty("progress", out var p) && p.TryGetInt64(out var n) ? n : 0,
                        State = state,
                        Error = state == "error" ? Str(task, "message") ?? "PikPak 离线下载失败" : null,
                    });
                }
            }

            pageToken = Str(root, "next_page_token") ?? string.Empty;
            if (string.IsNullOrEmpty(pageToken)) break;
        }

        return list;
    }

    /// <inheritdoc />
    public async Task DeleteOfflineTasksAsync(
        IReadOnlyList<string> taskIds, bool deleteFiles, CancellationToken ct = default)
    {
        if (taskIds.Count == 0) return;

        foreach (var id in taskIds)
        {
            var url = $"{ApiUrl}/drive/v1/tasks?task_ids={Uri.EscapeDataString(id)}" +
                      $"&delete_files={(deleteFiles ? "true" : "false")}";
            using var req = await AuthorizedAsync(HttpMethod.Delete, url, null, ct).ConfigureAwait(false);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) continue;

            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"PikPak 删除离线任务失败: {text}");
        }
    }

    private async Task<string> ResolveFolderIdAsync(string dirPath, CancellationToken ct)
    {
        if (System is null)
            throw new InvalidOperationException("PikPak 驱动尚未初始化，无法提交离线下载任务");

        var node = await ResolvePathAsync(dirPath, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"PikPak 云端目录不存在: {dirPath}");
        if (!node.IsFolder)
            throw new InvalidOperationException($"PikPak 离线下载目标不是目录: {dirPath}");
        return node.Id;
    }

    private static string MapState(string? phase) => phase switch
    {
        "PHASE_TYPE_COMPLETE" => "complete",
        "PHASE_TYPE_ERROR" => "error",
        "PHASE_TYPE_RUNNING" => "running",
        _ => "pending",
    };

    private static long ParseLong(string? raw)
        => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static JsonDocument ParseJson(string body, string action)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"PikPak {action}失败: {body}");
        }
    }
}
