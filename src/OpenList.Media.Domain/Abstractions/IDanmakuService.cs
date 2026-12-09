using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 弹幕服务：本地弹幕文件（列举 / 读取）与在线拉取。
/// <para>
/// 与字幕分开成一套接口，理由有两条：
/// <list type="number">
///   <item>格式与用途都不同：字幕是 WebVTT 轨道（播放器原生渲染），弹幕是带时间、颜色、
///   轨道的独立数据流，前端要用自己的 canvas 引擎画，文件格式常见的是 B 站 XML / JSON。</item>
///   <item>在线拉取是**手动动作**（用户粘贴 BV 号才发请求），不能跟「跟着视频自动加载字幕」
///   混成同一条路径，否则一次播放就会替所有条目去打第三方接口。</item>
/// </list>
/// </para>
/// </summary>
public interface IDanmakuService
{
    /// <summary>列出条目所在目录里的弹幕文件（同名优先，其次名字里带 danmaku/弹幕 的）。</summary>
    Task<Resp<List<ItemDanmakuFile>>> ListFilesAsync(long itemId, User user, CancellationToken ct = default);

    /// <summary>
    /// 读取条目目录内的一个弹幕文件。
    /// 只允许条目文件所在目录下的 <c>.xml</c> / <c>.json</c>，否则就是任意路径读取接口。
    /// </summary>
    Task<Resp<byte[]>> ReadFileAsync(long itemId, string path, User user, CancellationToken ct = default);

    /// <summary>
    /// 按 BV 号 / av 号 / 视频链接拉取 B 站弹幕 XML（<c>&lt;i&gt;&lt;d p="..."&gt;文本&lt;/d&gt;&lt;/i&gt;</c>）。
    /// <para>
    /// 只由用户显式操作触发（前端「加载在线弹幕」按钮），不做任何自动匹配：
    /// 第三方站点有 Referer 校验与风控，默认抓取既不礼貌也不稳定。
    /// </para>
    /// </summary>
    Task<Resp<string>> FetchBiliAsync(string input, int page, CancellationToken ct = default);

    /// <summary>
    /// 拉取 B 站弹幕并**落盘**到视频同目录（`&lt;视频名&gt;.danmaku.xml`）。
    /// <para>
    /// 已存在就覆盖：这是「更新弹幕」的唯一语义，留旧文件反而会让播放器读到过期内容。
    /// 返回写入的 VFS 路径，调用方据此重新读一次本地文件（而不是把 XML 再传一遍）。
    /// </para>
    /// </summary>
    Task<Resp<string>> SaveBiliAsync(
        long itemId, string input, int page, string? videoPath, User user, CancellationToken ct = default);
}

/// <summary>条目目录里的一个弹幕文件。</summary>
public sealed class ItemDanmakuFile
{
    /// <summary>VFS 绝对路径。</summary>
    public string Path { get; set; } = string.Empty;
    /// <summary>文件名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>格式（xml / json，小写无点）。</summary>
    public string Format { get; set; } = string.Empty;
    /// <summary>对应的视频文件路径（同名优先），匹配不到时为空。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("video_path")]
    public string? VideoPath { get; set; }
}
