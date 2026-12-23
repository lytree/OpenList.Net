namespace OpenList.Infrastructure.Services;

/// <summary>
/// 重启对账的退避策略与并发限制。
/// </summary>
public sealed class TaskRecoveryOptions
{
    /// <summary>默认选项：10 秒、30 秒、1 分钟、5 分钟四档退避，之后转待确认。</summary>
    public static readonly TaskRecoveryOptions Default = new();

    /// <summary>外部服务暂不可用时的重试间隔；重试耗尽后转入待确认。</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
    ];

    /// <summary>启动对账的最大并发数（避免一个离线下载器拖慢其它任务）。</summary>
    public int MaxConcurrency { get; init; } = 4;
}
