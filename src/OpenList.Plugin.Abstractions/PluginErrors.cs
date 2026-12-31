namespace OpenList.Plugin.Abstractions;

/// <summary>
/// 宿主与插件共享的错误分类。超时与无权限不能被解释为“文件已删除”，只有明确的
/// <see cref="NotFound"/> 才表示确认不存在。
/// </summary>
public enum PluginErrorKind
{
    /// <summary>实例尚未完成配置。</summary>
    NotConfigured = 0,
    /// <summary>凭据或授权已过期，需要用户重新授权。</summary>
    AuthExpired = 1,
    /// <summary>被上游限流，可按 retryAfter 重试。</summary>
    RateLimited = 2,
    /// <summary>上游暂时不可用（网络、5xx、超时），结果未知。</summary>
    TemporarilyUnavailable = 3,
    /// <summary>上游明确确认对象不存在。</summary>
    NotFound = 4,
    /// <summary>目标已存在或版本冲突。</summary>
    Conflict = 5,
    /// <summary>插件不支持该能力或该参数组合。</summary>
    NotSupported = 6,
    /// <summary>调用方取消。</summary>
    Cancelled = 7,
    /// <summary>请求参数不合法。</summary>
    InvalidRequest = 8,
    /// <summary>其他未分类错误。</summary>
    Unknown = 9,
}

/// <summary>插件抛出的标准异常，宿主据此统一记录失败类型与可重试性。</summary>
public class PluginException : Exception
{
    public PluginException(
        PluginErrorKind kind,
        string message,
        bool? retryable = null,
        TimeSpan? retryAfter = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Retryable = retryable ?? IsSafeToRetry(kind);
        RetryAfter = retryAfter;
    }

    /// <summary>错误分类。</summary>
    public PluginErrorKind Kind { get; }

    /// <summary>是否可安全重试。提交结果未知的操作不应自动重试，须先查询回执。</summary>
    public bool Retryable { get; }

    /// <summary>建议的重试等待时间（限流或暂时不可用时由上游给出）。</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>只有限流与暂时不可用默认可安全重试。</summary>
    public static bool IsSafeToRetry(PluginErrorKind kind)
        => kind is PluginErrorKind.RateLimited or PluginErrorKind.TemporarilyUnavailable;
}

/// <summary>插件常抛错误的便捷构造。</summary>
public static class PluginErrors
{
    public static PluginException NotConfigured(string message)
        => new(PluginErrorKind.NotConfigured, message);

    public static PluginException AuthExpired(string message)
        => new(PluginErrorKind.AuthExpired, message);

    public static PluginException RateLimited(string message, TimeSpan? retryAfter = null)
        => new(PluginErrorKind.RateLimited, message, retryable: true, retryAfter: retryAfter);

    public static PluginException Unavailable(string message, TimeSpan? retryAfter = null, Exception? inner = null)
        => new(PluginErrorKind.TemporarilyUnavailable, message, retryable: true, retryAfter: retryAfter, innerException: inner);

    public static PluginException NotFound(string message)
        => new(PluginErrorKind.NotFound, message, retryable: false);

    public static PluginException Conflict(string message)
        => new(PluginErrorKind.Conflict, message, retryable: false);

    public static PluginException NotSupported(string message)
        => new(PluginErrorKind.NotSupported, message, retryable: false);

    public static PluginException Cancelled(string message = "Operation cancelled.")
        => new(PluginErrorKind.Cancelled, message, retryable: false);

    public static PluginException InvalidRequest(string message)
        => new(PluginErrorKind.InvalidRequest, message, retryable: false);
}
