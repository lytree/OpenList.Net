using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 创作者身份治理：别名维护与合并。
/// <para>
/// 同一个人可能因不同来源（TMDB 翻译名、本地 NFO 手写名、番号域别名）落成多条
/// <see cref="MediaPerson"/> 行，导致作品被拆散在几个页面里。合并把来源的关联迁到目标、
/// 把来源名字记进目标别名，并给来源行打上 <see cref="MediaPerson.MergedIntoId"/> 指向目标
/// —— 不删行，旧 id 的链接与历史数据仍然可解析到目标。
/// </para>
/// <para>写操作仅管理台可用（单用户产品下 = 已登录）。</para>
/// </summary>
public interface IMediaPersonService
{
    /// <summary>整体替换人物别名集合（去空白、忽略大小写去重）。</summary>
    Task<Resp<MediaPerson>> SetAliasesAsync(
        long personId, IReadOnlyList<string> aliases, User user, CancellationToken ct = default);

    /// <summary>把 <paramref name="sourceId"/> 合并进 <paramref name="targetId"/>，返回目标人物。</summary>
    Task<Resp<MediaPerson>> MergeAsync(
        long targetId, long sourceId, User user, CancellationToken ct = default);
}

/// <summary>合并人物请求。</summary>
public sealed class MergePersonReq
{
    /// <summary>被合并掉的人物 id。</summary>
    [JsonPropertyName("source_id")]
    public long SourceId { get; set; }
}

/// <summary>设置人物别名请求。</summary>
public sealed class SetPersonAliasesReq
{
    /// <summary>别名集合（整体替换）。</summary>
    public List<string> Aliases { get; set; } = [];
}
