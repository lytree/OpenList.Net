namespace OpenList.Core.Models;

/// <summary>
/// 定时备份计划（表 <c>x_backup_plans</c>）。
/// <para>
/// 默认关闭；启用后按 <see cref="TimeZone"/> + <see cref="TimeOfDay"/> 的本地时点
/// 触发一次完整数据库备份。加密密码只保存经过本机密钥封装的密文
/// （<see cref="Secret"/>），密钥文件缺失或损坏时计划停止执行，绝不改为明文导出。
/// </para>
/// </summary>
public sealed class BackupPlan
{
    /// <summary>计划 id。</summary>
    public long Id { get; set; }
    /// <summary>显示名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>是否启用定时执行；默认关闭。</summary>
    public bool Enabled { get; set; }
    /// <summary>IANA 或系统时区标识（如 <c>Asia/Shanghai</c>、<c>UTC</c>）。</summary>
    public string TimeZone { get; set; } = "UTC";
    /// <summary>本地执行时间（<c>HH:mm</c>）。</summary>
    public string TimeOfDay { get; set; } = "03:00";
    /// <summary>本地保留份数（至少保留最后一份有效副本）。</summary>
    public int Retention { get; set; } = 7;
    /// <summary>本地备份存放目录（绝对路径）。</summary>
    public string Directory { get; set; } = string.Empty;
    /// <summary>是否加密备份。启用时必须有可用的封装凭据。</summary>
    public bool Encrypt { get; set; } = true;
    /// <summary>经 <c>BackupSecretProtector</c> 封装的加密密码；未启用加密时为 null。</summary>
    public string? Secret { get; set; }
    /// <summary>可选异地副本目录（绝对路径）；为空表示不做异地副本。</summary>
    public string? OffsiteDirectory { get; set; }
    /// <summary>异地副本保留份数（至少保留最后一份有效副本）。</summary>
    public int OffsiteRetention { get; set; } = 7;
    /// <summary>最近一次本地备份校验成功的完成时间。</summary>
    public DateTimeOffset? LastSuccessAt { get; set; }
    /// <summary>最近一次执行开始时间。</summary>
    public DateTimeOffset? LastRunAt { get; set; }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>更新时间。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 一次定时 / 手动备份执行记录（表 <c>x_backup_runs</c>）。
/// <para>
/// <see cref="WindowStart"/> 是调度计划的时间窗起点（UTC），同一计划同一时间窗
/// 由唯一索引保证只执行一次；手动触发为 null。本地与异地副本分别记录状态，
/// 异地失败时本地已完成，整次执行标为 <c>partial</c>，可单独重传异地副本。
/// </para>
/// </summary>
public sealed class BackupRun
{
    /// <summary>执行记录 id。</summary>
    public long Id { get; set; }
    /// <summary>所属计划 id。</summary>
    public long PlanId { get; set; }
    /// <summary>触发方式：<c>scheduled</c> 或 <c>manual</c>。</summary>
    public string Trigger { get; set; } = "scheduled";
    /// <summary>调度时间窗（UTC）；手动执行为 null。</summary>
    public DateTimeOffset? WindowStart { get; set; }
    /// <summary>整体状态：<c>running / completed / partial / failed</c>。</summary>
    public string State { get; set; } = "running";
    /// <summary>失败或部分失败的机器可读原因码（如 <c>credential_unavailable</c>）。</summary>
    public string? ErrorCode { get; set; }
    /// <summary>失败或部分失败说明。</summary>
    public string? Error { get; set; }
    /// <summary>开始时间。</summary>
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>结束时间。</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>本地备份完整路径（已通过完整性校验并改名落盘后填写）。</summary>
    public string? LocalFile { get; set; }
    /// <summary>本地备份字节数。</summary>
    public long LocalBytes { get; set; }
    /// <summary>本地备份是否已完成完整性校验。</summary>
    public bool LocalVerified { get; set; }
    /// <summary>本地副本是否已按保留策略清理。</summary>
    public bool LocalPruned { get; set; }
    /// <summary>校验通过的备份行数快照。</summary>
    public long TotalRows { get; set; }
    /// <summary>异地副本状态：<c>none / pending / verified / failed</c>。</summary>
    public string OffsiteState { get; set; } = "none";
    /// <summary>异地备份完整路径（校验通过并改名落盘后填写）。</summary>
    public string? OffsiteFile { get; set; }
    /// <summary>异地副本失败原因（含 <c>credential_unavailable</c> 等码）。</summary>
    public string? OffsiteError { get; set; }
    /// <summary>异地副本是否已按保留策略清理。</summary>
    public bool OffsitePruned { get; set; }
}
