using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 批量整理服务：生成计划、确认执行、取消计划与撤销。
/// <para>
/// 与单项整理（<c>MediaOperation</c>）并行存在：单项接口与历史保持兼容，批量整理按
/// 「批次 → 分组 → 明细」持久化，确认只提交计划 id、修订号与选中组；执行前重新核对整组，
/// 组内失败即停止该组；撤销逆序回滚成功项，复查目标身份与原路径占用后仍不满足的留在原处并说明原因。
/// </para>
/// </summary>
public interface IMediaOrganizeService
{
    /// <summary>
    /// 生成整理计划（只落计划与分组明细，不建目录、不移动文件）。
    /// 同库较早的 <c>preview</c> 计划会被标记为 <c>superseded</c>。
    /// </summary>
    Task<Resp<OrganizeBatchView>> PlanAsync(
        long libraryId, OrganizePlanRequest request, OpenList.Core.Models.User user, CancellationToken ct = default);

    /// <summary>列出某库最近的批量整理批次（含各组计数，不返回明细）。</summary>
    Task<Resp<List<OrganizeBatchSummary>>> ListAsync(long libraryId, OpenList.Core.Models.User user, CancellationToken ct = default);

    /// <summary>读取单个批次（含分组与逐项明细）。</summary>
    Task<Resp<OrganizeBatchView>> GetAsync(long batchId, OpenList.Core.Models.User user, CancellationToken ct = default);

    /// <summary>确认并执行计划中选中的可执行组。</summary>
    Task<Resp<OrganizeBatchView>> ConfirmAsync(
        long batchId, OrganizeConfirmRequest request, OpenList.Core.Models.User user, CancellationToken ct = default);

    /// <summary>取消尚未执行的计划（仅 <c>preview</c> 状态；已完成项需另行撤销）。</summary>
    Task<Resp<OrganizeBatchView>> CancelAsync(
        long batchId, OrganizeRevisionRequest request, OpenList.Core.Models.User user, CancellationToken ct = default);

    /// <summary>撤销本批次已完成的移动：逆序复查并移回原路径，受阻项留在原处并记录原因。</summary>
    Task<Resp<OrganizeBatchView>> UndoAsync(
        long batchId, OrganizeRevisionRequest request, OpenList.Core.Models.User user, CancellationToken ct = default);

    /// <summary>
    /// 启动对账：把上次进程中断时停留在 <c>running</c> / <c>undoing</c> 的批次收敛到确定状态。
    /// 只有能确认目标身份（目标存在、源已消失、大小一致）的项才补记路径并记为完成，其余转人工核对。
    /// 不自动重放任何移动。
    /// </summary>
    Task RecoverAsync(CancellationToken ct = default);
}

/// <summary>生成批量整理计划的请求。</summary>
public sealed class OrganizePlanRequest
{
    /// <summary>模板预设：<c>movie</c>（默认）或 <c>series</c>。</summary>
    public string Preset { get; set; } = "movie";

    /// <summary>自定义路径模板；为空时使用预设默认模板。</summary>
    public string? Pattern { get; set; }

    /// <summary>范围：仅这些媒体条目（可选）。</summary>
    public long[]? ItemIds { get; set; }

    /// <summary>范围：仅这些媒体文件（可选，与 ItemIds 同时给出时取交集）。</summary>
    public long[]? FileIds { get; set; }
}

/// <summary>确认计划的请求：只提交计划 id、修订号与选中组。</summary>
public sealed class OrganizeConfirmRequest
{
    public int Revision { get; set; }
    public long[] GroupIds { get; set; } = [];
}

/// <summary>取消 / 撤销请求：携带当前修订号，过期界面操作返回 409。</summary>
public sealed class OrganizeRevisionRequest
{
    public int Revision { get; set; }
}

/// <summary>批量整理批次（含分组与明细）。</summary>
public sealed class OrganizeBatchView
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public string Preset { get; set; } = string.Empty;
    public string Pattern { get; set; } = string.Empty;
    public int Revision { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int ReadyGroups { get; set; }
    public int ConflictGroups { get; set; }
    public int SkippedGroups { get; set; }
    public int ItemCount { get; set; }
    public bool ReviewRequired { get; set; }
    public List<OrganizeGroupView> Groups { get; set; } = [];
}

/// <summary>批次列表里的摘要（不含分组明细）。</summary>
public sealed class OrganizeBatchSummary
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public string Preset { get; set; } = string.Empty;
    public string Pattern { get; set; } = string.Empty;
    public int Revision { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int ReadyGroups { get; set; }
    public int ConflictGroups { get; set; }
    public int SkippedGroups { get; set; }
    public int ItemCount { get; set; }
    public bool ReviewRequired { get; set; }
}

/// <summary>整理计划里的一个组（一个视频 + 同版本字幕 / NFO）。</summary>
public sealed class OrganizeGroupView
{
    public long Id { get; set; }
    public long BatchId { get; set; }
    public int Ordinal { get; set; }
    public string Label { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<OrganizeItemView> Items { get; set; } = [];
}

/// <summary>整理计划里的一条文件明细。</summary>
public sealed class OrganizeItemView
{
    public long Id { get; set; }
    public long BatchId { get; set; }
    public long GroupId { get; set; }
    public long? FileId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public long Size { get; set; }
    public long Stamp { get; set; }
    public string? Storage { get; set; }
    public string? StorageVersion { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
