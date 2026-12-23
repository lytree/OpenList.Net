namespace OpenList.Media.Domain;

/// <summary>
/// Jellyfin 客户端验证记录（0.9.3），映射数据库 <c>x_jellyfin_clients</c> 表。
/// <para>
/// 只用于管理台展示与留档：每组记录客户端、版本、系统、设备、样本、服务端提交与逐项结果。
/// <see cref="Result"/> 只有 <c>passed</c> 才视为「已验证」；其余组合继续标记为实验性。
/// 本表不参与播放或认证决策，回退时可直接忽略。
/// </para>
/// </summary>
public sealed class JellyfinClientRecord
{
    /// <summary>主键。</summary>
    public long Id { get; set; }

    /// <summary>客户端名称（如 <c>Jellyfin Android TV</c>）。</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>客户端版本号。</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>操作系统 / 平台版本（如 <c>Android 12</c>）。</summary>
    public string Platform { get; set; } = string.Empty;

    /// <summary>设备型号（如 <c>Chromecast with Google TV</c>）。</summary>
    public string Device { get; set; } = string.Empty;

    /// <summary>验证用样本（如 <c>sample-720p.mp4</c>）。</summary>
    public string Sample { get; set; } = string.Empty;

    /// <summary>验证时的服务端提交（短 SHA 或完整 SHA，可为空）。</summary>
    public string ServerCommit { get; set; } = string.Empty;

    /// <summary>
    /// 验证结果：<c>passed</c>（全流程通过，列为已验证）、<c>partial</c>（部分通过）、
    /// <c>failed</c>（未通过）。默认 <c>partial</c>，避免误把未验证组合标为通过。
    /// </summary>
    public string Result { get; set; } = JellyfinClientResults.Partial;

    /// <summary>逐项结果（每行一项，如登录 / 浏览 / 播放 / 进度 / 退出）。</summary>
    public string Steps { get; set; } = string.Empty;

    /// <summary>备注与已知限制，可为空。</summary>
    public string? Notes { get; set; }

    /// <summary>最近一次验证时间；仅 <c>passed</c> 时有值。</summary>
    public DateTimeOffset? VerifiedAt { get; set; }

    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>更新时间。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Jellyfin 客户端验证结果取值。</summary>
public static class JellyfinClientResults
{
    public const string Passed = "passed";
    public const string Partial = "partial";
    public const string Failed = "failed";

    /// <summary>合法取值集合（不区分大小写归一为小写）。</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Passed, Partial, Failed,
    };

    /// <summary>归一化并校验结果值；非法返回 null。</summary>
    public static string? Normalize(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return All.Contains(normalized) ? normalized : null;
    }
}
