using System.Text.Json.Serialization;

namespace OpenList.Infrastructure.OfflineDownload;

/// <summary>
/// 迅雷云盘私有 API 的 DTO（仅离线下载所需的最小集合）。
/// 字段名对齐 Go 参考实现 <c>drivers/thunder/types.go</c>。
/// </summary>
internal sealed class ThunderTokenResponse
{
    [JsonPropertyName("token_type")] public string TokenType { get; set; } = "";
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("expires_in")] public long ExpiresIn { get; set; }
    [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonPropertyName("sub")] public string Sub { get; set; } = "";
}

/// <summary>迅雷统一的错误响应（成功时 <c>error</c> 通常为空或 "success"）。</summary>
internal sealed class ThunderErrorResponse
{
    [JsonPropertyName("error_code")] public long ErrorCode { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }

    [JsonIgnore]
    public bool IsError => Error != "success"
        && (ErrorCode != 0 || !string.IsNullOrEmpty(Error) || !string.IsNullOrEmpty(ErrorDescription));

    public override string ToString()
        => $"thunder error {ErrorCode}: {Error} {ErrorDescription}".Trim();
}

internal sealed class ThunderCaptchaRequest
{
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("captcha_token")] public string CaptchaToken { get; set; } = "";
    [JsonPropertyName("client_id")] public string ClientId { get; set; } = "";
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("meta")] public Dictionary<string, string> Meta { get; set; } = [];
    [JsonPropertyName("redirect_uri")] public string RedirectUri { get; set; } = "";
}

internal sealed class ThunderCaptchaResponse
{
    [JsonPropertyName("captcha_token")] public string CaptchaToken { get; set; } = "";
    [JsonPropertyName("expires_in")] public long ExpiresIn { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

/// <summary>离线下载任务（<c>GET /drive/v1/tasks</c> 的元素）。</summary>
public sealed class ThunderOfflineTask
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("file_id")] public string FileId { get; set; } = "";
    [JsonPropertyName("file_name")] public string FileName { get; set; } = "";
    [JsonPropertyName("file_size")] public string FileSize { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("phase")] public string Phase { get; set; } = "";
    [JsonPropertyName("progress")] public int Progress { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
}

internal sealed class ThunderTaskListResponse
{
    [JsonPropertyName("next_page_token")] public string NextPageToken { get; set; } = "";
    [JsonPropertyName("tasks")] public List<ThunderOfflineTask> Tasks { get; set; } = [];
}

/// <summary>提交离线下载后的响应，只需任务本身（<c>task.id</c>）。</summary>
internal sealed class ThunderOfflineAddResponse
{
    [JsonPropertyName("task")] public ThunderOfflineTask? Task { get; set; }
    [JsonPropertyName("upload_type")] public string UploadType { get; set; } = "";
}

/// <summary>云盘文件/目录条目。</summary>
public sealed class ThunderFile
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("parent_id")] public string ParentId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public string Size { get; set; } = "";
    [JsonPropertyName("web_content_link")] public string WebContentLink { get; set; } = "";

    [JsonIgnore] public bool IsFolder => Kind == ThunderApiClient.FolderKind;
    [JsonIgnore] public long SizeBytes => long.TryParse(Size, out var n) ? n : 0;
}

internal sealed class ThunderFileListResponse
{
    [JsonPropertyName("next_page_token")] public string NextPageToken { get; set; } = "";
    [JsonPropertyName("files")] public List<ThunderFile> Files { get; set; } = [];
}

/// <summary>迅雷 API 返回的可读错误。</summary>
public sealed class ThunderApiException(string message) : Exception(message);
