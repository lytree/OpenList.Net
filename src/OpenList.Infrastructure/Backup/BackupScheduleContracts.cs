namespace OpenList.Infrastructure.Backup;

/// <summary>创建 / 更新定时备份计划的请求。</summary>
public sealed class BackupPlanRequest
{
    public string? Name { get; set; }
    public bool Enabled { get; set; }
    public string? TimeZone { get; set; }
    public string? TimeOfDay { get; set; }
    public int Retention { get; set; } = 7;
    public string? Directory { get; set; }
    public bool Encrypt { get; set; } = true;
    /// <summary>新建加密计划或更换密码时填写；更新时留空表示沿用已保存的凭据。</summary>
    public string? Password { get; set; }
    public string? OffsiteDirectory { get; set; }
    public int OffsiteRetention { get; set; } = 7;
}

/// <summary>定时备份计划视图（含下次运行、最近成功时间与凭据可用性）。</summary>
public sealed class BackupPlanView
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string TimeZone { get; set; } = string.Empty;
    public string TimeOfDay { get; set; } = string.Empty;
    public int Retention { get; set; }
    public string Directory { get; set; } = string.Empty;
    public bool Encrypt { get; set; }
    public bool HasPassword { get; set; }
    public string? OffsiteDirectory { get; set; }
    public int OffsiteRetention { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool CredentialAvailable { get; set; }
    public string? LastRunState { get; set; }
    public string? LastRunErrorCode { get; set; }
    public string? LastRunError { get; set; }
    public string? LastOffsiteState { get; set; }
}

/// <summary>备份执行记录视图。</summary>
public sealed class BackupRunView
{
    public long Id { get; set; }
    public long PlanId { get; set; }
    public string? PlanName { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public DateTimeOffset? WindowStart { get; set; }
    public string State { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LocalFile { get; set; }
    public long LocalBytes { get; set; }
    public bool LocalVerified { get; set; }
    public bool LocalPruned { get; set; }
    public long TotalRows { get; set; }
    public string OffsiteState { get; set; } = "none";
    public string? OffsiteFile { get; set; }
    public string? OffsiteError { get; set; }
    public bool OffsitePruned { get; set; }
    public bool CanRetryOffsite { get; set; }
}

/// <summary>
/// 进程内互斥门：串行化手动触发、调度执行与异地重传，避免同一计划并发写副本。
/// 跨进程的唯一性仍由 <c>(PlanId, WindowStart)</c> 唯一索引兜底。
/// </summary>
public sealed class BackupScheduleCoordinator
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}
