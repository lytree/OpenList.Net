namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 一次扫描声明的覆盖范围。
/// <para>
/// <see cref="Selection"/> 表示只有局部候选（例如 <c>PersistAsync</c> 直接给一批路径，或局部入库），
/// 对未选范围没有任何结论；只有明确声明为 <see cref="Full"/> 且遍历完整时，才允许产生缺失判定。
/// </para>
/// </summary>
public enum ScanScope
{
    /// <summary>局部范围：不得据此判断其他文件已消失。</summary>
    Selection = 0,
    /// <summary>整库范围：遍历完整时可作为缺失判定的证据。</summary>
    Full = 1,
}

/// <summary>扫描无法证明覆盖完整时的稳定原因码（日志、诊断与界面筛选共用）。</summary>
public static class MediaScanFailureCodes
{
    /// <summary>列目录返回非 200 或空载荷。</summary>
    public const string ReadFailed = "read_failed";
    /// <summary>分页在达到总数前提前结束（缺页）。</summary>
    public const string MissingPage = "missing_page";
    /// <summary>同一目录的分页出现重复条目。</summary>
    public const string DuplicatePage = "duplicate_page";
    /// <summary>分页总数漂移或与去重后数量不一致。</summary>
    public const string CountDrift = "count_drift";
    /// <summary>目录读取看似成功但整棵树为空，无法确认来源是否在线。</summary>
    public const string UnverifiedEmpty = "unverified_empty";
    /// <summary>扫描期间来源或挂载代次发生变化。</summary>
    public const string SourceChanged = "source_changed";
    /// <summary>虚拟根下的子挂载缺失或未成功挂载。</summary>
    public const string SubmountMissing = "submount_missing";
    /// <summary>目录返回了非单段文件名，无法安全限定扫描范围。</summary>
    public const string InvalidEntry = "invalid_entry";
    /// <summary>扫描证据或既有文件关联跨越明确的根边界。</summary>
    public const string RootConflict = "root_conflict";
}

/// <summary>
/// 一次目录遍历的覆盖证据：给收尾阶段判断「能否据此认定文件已消失」。
/// </summary>
/// <param name="Directories">成功读取的目录数。</param>
/// <param name="Entries">读到的条目总数（目录 + 文件，去重后）。</param>
/// <param name="ExcludedPaths">被库规则排除的视频路径（仍存在于来源，不得按缺失处理）。</param>
public sealed record WalkCoverage(
    int Directories,
    int Entries,
    IReadOnlySet<string> ExcludedPaths)
{
    /// <summary>空覆盖（未遍历任何目录）。</summary>
    public static WalkCoverage Empty { get; } = new(0, 0, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>整棵树没有读到任何条目：可能是真的空目录，也可能是驱动把离线折算成了空列表。</summary>
    public bool IsEmpty => Entries == 0;

    /// <summary>被库规则排除的视频数量。</summary>
    public int ExcludedVideos => ExcludedPaths.Count;
}

/// <summary>
/// 目录遍历无法证明完整时抛出（非 200、空载荷、缺页、重复页、总数漂移等）。
/// <para>
/// 调用方必须把它当作「本轮扫描未完成」处理：保留已落库的新增批次，不得据此移除旧记录、
/// 不得推进库的最近成功扫描时间。
/// </para>
/// </summary>
public sealed class MediaScanIncompleteException : Exception
{
    /// <summary>稳定原因码（见 <see cref="MediaScanFailureCodes"/>）。</summary>
    public string Code { get; }

    /// <summary>发生失败的目录路径（VFS 绝对路径）。</summary>
    public string Path { get; }

    /// <summary>创建遍历不完整异常。</summary>
    /// <param name="code">原因码。</param>
    /// <param name="path">失败目录。</param>
    /// <param name="detail">可选的补充说明（仅进诊断，不含凭据）。</param>
    public MediaScanIncompleteException(string code, string path, string? detail = null)
        : base(detail is null
            ? $"scan incomplete: {code} at {path}"
            : $"scan incomplete: {code} at {path} ({detail})")
    {
        Code = code;
        Path = path;
    }
}
